using System.Text.Json;
using CrossChat.Data;
using CrossChat.Data.Entities;
using CrossChat.Helpers;
using CrossChat.Integrations.Enums;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Interfaces.Google;
using CrossChat.Worker.Contracts;
using CrossChat.Worker.Jobs;
using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Quartz;
using StackExchange.Redis;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using static CrossChat.Helpers.TimeZoneHelper;
using static CrossChat.Infrastructure.Constants.AppConstants;

namespace CrossChat.Controllers
{
	[ApiController]
	[Route("telegram-system/webhook")]
	public class TelegramSystemWebhookController : ControllerBase
	{
		private readonly AppDbContext _db;
		private readonly IDistributedCache _cache;
		private readonly ILogger<TelegramSystemWebhookController> _logger;
		private readonly ITelegramBotClient _telegramBotClient;
		private readonly IServiceScopeFactory _serviceScopeFactory;
		private readonly ITelegramService _telegramService;
		private readonly IGoogleDriveUploader _googleDriveUploader;
		private readonly IConnectionMultiplexer _redis;
		private readonly IInboxService _inboxService;
		private readonly IPublishEndpoint _publishEndpoint;
		private readonly ISchedulerFactory _schedulerFactory;
		private readonly IConfiguration _configuration;
		private readonly IMessageScheduler _messageScheduler;

		public TelegramSystemWebhookController(
			AppDbContext db,
			IDistributedCache cache,
			ILogger<TelegramSystemWebhookController> logger,
			ITelegramBotClient telegramBotClient,
			IServiceScopeFactory serviceScopeFactory,
			ITelegramService telegramService,
			IGoogleDriveUploader googleDriveUploader,
			IConnectionMultiplexer redis,
			IInboxService inboxService,
			IPublishEndpoint publishEndpoint,
			ISchedulerFactory schedulerFactory,
			IConfiguration configuration,
			IMessageScheduler messageScheduler)
		{
			_db = db;
			_cache = cache;
			_logger = logger;
			_telegramBotClient = telegramBotClient;
			_serviceScopeFactory = serviceScopeFactory;
			_telegramService = telegramService;
			_googleDriveUploader = googleDriveUploader;
			_redis = redis;
			_inboxService = inboxService;
			_publishEndpoint = publishEndpoint;
			_schedulerFactory = schedulerFactory;
			_configuration = configuration;
			_messageScheduler = messageScheduler;
		}

		public async Task RunLocalBotListener()
		{
			try
			{
				var stoppingToken = CancellationToken.None;

				var receiverOptions = new ReceiverOptions
				{
					AllowedUpdates = _telegramService.GetAllowedUpdates()
				};

				// Запускаем прослушивание с помощью нашего исправленного HandleUpdateAsync
				_telegramBotClient.StartReceiving(
					HandleUpdateAsync,
					HandleErrorAsync,
					receiverOptions,
					stoppingToken
				);

				Console.WriteLine("✅ Локальный Telegram-слушатель успешно запущен!");

				// Бесконечное ожидание работы
				while (!stoppingToken.IsCancellationRequested)
				{
					await Task.Delay(1000, stoppingToken);
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine(ex);
			}
		}

		private async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken ct)
		{
			using (var scope = _serviceScopeFactory.CreateScope())
			{
				var s = scope.ServiceProvider.GetRequiredService<TelegramSystemWebhookController>();
				await s.Receive(update);
			}
		}

		private Task HandleErrorAsync(ITelegramBotClient botClient, Exception error, CancellationToken ct)
		{
			Console.WriteLine(error);
			return Task.CompletedTask;
		}

		[HttpPost]
		public async Task<IActionResult> Receive([FromBody] Update update)
		{
			try
			{
				// ===================================================================
				// 1. СЦЕНАРИЙ: Сообщения боту (/start или /start link_xxxx)
				// ===================================================================
				if (update.Type == UpdateType.Message && update.Message?.Text != null)
				{
					var text = update.Message.Text.Trim();
					var tgUserId = update.Message.From!.Id;

					// А. Обычный вызов /start (если бота нашли через поиск)
					if (text == "/start")
					{
						// Создаем красивую кнопку-ссылку на ваш сайт
						var inlineKeyboard = new InlineKeyboardMarkup(new[]
						{
							InlineKeyboardButton.WithUrl("🌐 Перейти на сайт CrossChat", APP_URL)
						});

						await _telegramBotClient.SendMessage(
							chatId: tgUserId,
							text: "👋 <b>Приветствуем в CrossChat!</b>\n\n" +
								  "Я системный бот платформы кроссплатформенного автопостинга и нейро-автоответов.\n\n" +
								  "<b>Как подключить ваш Telegram-канал:</b>\n" +
								  "1. Зайдите в личный кабинет на нашем сайте.\n" +
								  "2. Нажмите кнопку <b>«Привязать Telegram»</b>.\n" +
								  "3. Добавьте меня администратором в ваш канал с правом публикации сообщений.",
							parseMode: ParseMode.Html,
							replyMarkup: inlineKeyboard
						);

						return Ok();
					}

					// Б. Запуск по специальной ссылке с кодом привязки (/start link_xxxx)
					if (text.StartsWith("/start link_"))
					{
						var code = text.Replace("/start link_", "").Trim();
						var userIdStr = await _cache.GetStringAsync($"tg_link:{code}");

						if (!string.IsNullOrEmpty(userIdStr) && int.TryParse(userIdStr, out var userId))
						{
							var user = await _db.Users.FindAsync(userId);
							if (user != null)
							{
								user.TelegramUserId = tgUserId;
								await _db.SaveChangesAsync();

								await _cache.RemoveAsync($"tg_link:{code}");

								await SendBotMessageAsync(tgUserId,
									"✅ <b>Ваш Telegram-аккаунт успешно привязан к CrossChat!</b>\n\nТеперь добавьте бота <b>@cros_hub_bot</b> администратором в ваш канал с правом публикации сообщений.");
								return Ok();
							}
						}
						else
						{
							// Если код устарел (прошло больше 15 минут)
							await SendBotMessageAsync(tgUserId,
								"⚠️ <b>Ссылка привязки устарела или недействительна.</b>\n\nПожалуйста, сгенерируйте новую ссылку в личном кабинете на сайте.");
							return Ok();
						}
					}

					// В. Подготовка нового/купленного аккаунта к привязке в режиме Секретаря (/start sec_xxxx)
					if (text.StartsWith("/start sec_"))
					{
						var code = text.Replace("/start sec_", "").Trim();
						var redisDb = _redis.GetDatabase();
						var payloadJson = await redisDb.StringGetAsync($"tg_sec_link:{code}");

						if (payloadJson.HasValue)
						{
							// Сохраняем привязку на ID ИМЕННО ЭТОГО (купленного) Telegram-аккаунта (User.TelegramUserId НЕ трогаем!)
							await redisDb.StringSetAsync($"tg_sec_ready:{tgUserId}", payloadJson.ToString(), TimeSpan.FromMinutes(30));
							await redisDb.KeyDeleteAsync($"tg_sec_link:{code}");

							await SendBotMessageAsync(tgUserId,
								"✅ <b>Этот Telegram-аккаунт готов к подключению!</b>\n\n" +
								"Теперь откройте на этом же аккаунте:\n" +
								"<b>Настройки → Изм. → Автоматизация чатов</b> (или <i>Telegram Business → Чат-боты</i>) и добавьте <b>@cros_hub_bot</b>.");
							return Ok();
						}
						else
						{
							await SendBotMessageAsync(tgUserId,
								"⚠️ <b>Ссылка привязки Секретаря устарела или недействительна.</b>\n\nСгенерируйте новую на сайте CrossChat.");
							return Ok();
						}
					}

					if (text == "/stats")
					{
						var adminIdStr = _configuration["TELEGRAM_ADMIN_ID"] ?? Environment.GetEnvironmentVariable("TELEGRAM_ADMIN_ID");
						if (long.TryParse(adminIdStr, out var adminId) && tgUserId == adminId)
						{
							await SendBotMessageAsync(tgUserId, "⏳ Запускаю сбор статистики БД и Render...");

							var scheduler = await _schedulerFactory.GetScheduler();
							var data = new JobDataMap { { "force", true } };
							await scheduler.TriggerJob(new JobKey(nameof(WeeklySystemStatsJob)), data);
						}
						return Ok();
					}
				}

				// ===================================================================
				// 1А. СЦЕНАРИЙ: Личные сообщения каналу ("Написать каналу" -> Инбокс + ИИ)
				// ===================================================================
				if (update.Type == UpdateType.Message &&
					update.Message != null &&
					update.Message.Chat.IsDirectMessages)
				{
					var msg = update.Message;

					if (msg.DirectMessagesTopic == null || msg.From?.IsBot == true || IsTelegramServiceMessage(msg))
						return Ok();

					long directChatId = msg.Chat.Id;
					long topicId = msg.DirectMessagesTopic.TopicId;

					// 1. Находим родительский канал
					var channel = await _db.TelegramChannelSettings
						.FirstOrDefaultAsync(c => c.DirectMessagesChatId == directChatId && !c.IsGroup);

					if (channel == null)
					{
						var fullChat = await _telegramBotClient.GetChat(directChatId);
						if (fullChat.ParentChat != null)
						{
							channel = await _db.TelegramChannelSettings
								.FirstOrDefaultAsync(c => c.ChannelId == fullChat.ParentChat.Id && !c.IsGroup);

							if (channel != null)
							{
								channel.DirectMessagesChatId = directChatId;
								await _db.SaveChangesAsync();
							}
						}
					}

					if (channel == null) return Ok();

					string? tgFileId = null;
					string? tgMediaType = null;

					if (msg.Photo != null && msg.Photo.Length > 0)
					{
						tgFileId = msg.Photo[^1].FileId;
						tgMediaType = "image";
					}
					else if (msg.Video != null)
					{
						tgFileId = msg.Video.FileId;
						tgMediaType = "video";
					}
					else if (msg.VideoNote != null)
					{
						tgFileId = msg.VideoNote.FileId;
						tgMediaType = "video";
					}
					else if (msg.Voice != null)
					{
						tgFileId = msg.Voice.FileId;
						tgMediaType = "audio";
					}
					else if (msg.Audio != null)
					{
						tgFileId = msg.Audio.FileId;
						tgMediaType = "audio";
					}

					string? mediaUrlForInbox = !string.IsNullOrEmpty(tgFileId) ? $"tg_file:{tgFileId}" : null;

					string incomingText = !string.IsNullOrWhiteSpace(msg.Text) ? msg.Text.Trim()
						: !string.IsNullOrWhiteSpace(msg.Caption) ? msg.Caption.Trim()
						: msg.Photo != null ? "📷 Фотография"
						: msg.Voice != null ? "🎙️ Голосовое сообщение"
						: msg.Video != null ? "🎬 Видеозапись"
						: msg.Sticker != null ? "[Стикер]"
						: "[Вложение]";

					string externalUserId = $"{directChatId}:{topicId}";
					string externalMsgId = $"tg_dm:{channel.Id}:{msg.MessageId}";

					var topicUser = msg.DirectMessagesTopic.User ?? msg.From;
					string? tgUsername = topicUser?.Username;
					string displayName = topicUser != null
						? (!string.IsNullOrWhiteSpace($"{topicUser.FirstName} {topicUser.LastName}".Trim())
							? $"{topicUser.FirstName} {topicUser.LastName}".Trim()
							: (!string.IsNullOrEmpty(tgUsername) ? $"@{tgUsername}" : "Подписчик Telegram"))
						: "Подписчик Telegram";

					// 2. Всегда создаём/находим диалог в Инбоксе
					var conv = await _inboxService.GetOrCreateConversationAsync(
						channel.ProfileId,
						(int)NetworkType.TelegramChannel,
						channel.Id,
						externalUserId,
						tgUsername,
						displayName,
						null);

					if (conv.ExternalChatId != topicId.ToString())
					{
						await _db.InboxConversations
							.Where(c => c.Id == conv.Id)
							.ExecuteUpdateAsync(s => s.SetProperty(c => c.ExternalChatId, topicId.ToString()));
					}

					// 3. Определяем, кто написал: сам владелец вручную в Telegram или подписчик
					bool isOwnerOrAdminReply =
						(msg.SenderChat != null && msg.SenderChat.Id == channel.ChannelId) ||
						(msg.DirectMessagesTopic.User != null && msg.From != null && msg.From.Id != msg.DirectMessagesTopic.User.Id);

					if (isOwnerOrAdminReply)
					{
						await _inboxService.SaveEchoMessageAsync(
							(int)NetworkType.TelegramChannel,
							channel.Id.ToString(),
							externalUserId,
							externalMsgId,
							incomingText,
							mediaUrlForInbox,
							tgMediaType);

						_logger.LogInformation("[TG Channel DM] 👤 Ответ владельца из Telegram сохранён в Инбокс #{ConvId}. ИИ на паузе 2ч.", conv.Id);
						return Ok();
					}

					// 4. Входящее от подписчика -> пушим в Инбокс мгновенно (даже если автоответ ИИ выключен!)
					await _inboxService.SaveIncomingMessageAsync(conv.Id, externalMsgId, incomingText, mediaUrlForInbox, tgMediaType);

					if (!channel.IsActive || !channel.IsDirectMessagesEnabled)
						return Ok();

					// 5. Дебаунс 12 сек для ИИ-ответа
					var redisDb = _redis.GetDatabase();
					var targetTimeKey = $"debounce:target_time:tg_dm:{channel.Id}:{topicId}";
					var activeTimerKey = $"debounce:timer_active:tg_dm:{channel.Id}:{topicId}";

					int delaySeconds = Random.Shared.Next(25, 41); // Случайно от 25 до 40 сек

					await redisDb.StringSetAsync(targetTimeKey, DateTime.UtcNow.AddSeconds(delaySeconds).Ticks.ToString(), TimeSpan.FromMinutes(10));
					bool isFirst = await redisDb.StringSetAsync(activeTimerKey, "1", TimeSpan.FromMinutes(10), When.NotExists);

					if (isFirst)
					{
						await _messageScheduler.SchedulePublish(
							DateTime.UtcNow.AddSeconds(12),
							new TelegramChannelDmReplyCommand
							{
								ConversationId = conv.Id,
								ChannelSettingsId = channel.Id,
								DirectChatId = directChatId,
								TopicId = topicId,
								SenderName = displayName,
								TriggerMessageId = msg.MessageId
							});

						_logger.LogInformation("[TG Channel DM] ⏳ Сообщение от {User} (канал '{Title}') поставлено в дебаунс (12с).",
							displayName, channel.ChannelTitle);
					}

					return Ok();
				}

				// ===================================================================
				// 1Б. СЦЕНАРИЙ: Сообщения в Группе / Супергруппе (комментарии к каналу)
				// ===================================================================
				if (update.Type == UpdateType.Message &&
					update.Message != null &&
					(update.Message.Chat.Type == ChatType.Group || update.Message.Chat.Type == ChatType.Supergroup))
				{
					var msg = update.Message;
					var groupId = msg.Chat.Id;

					var group = await _db.TelegramChannelSettings
						.FirstOrDefaultAsync(c => c.ChannelId == groupId && c.IsGroup);

					if (group != null)
					{
						// А. Мгновенная синхронизация названия/аватарки группы
						bool groupUpdated = false;
						if (!string.IsNullOrEmpty(msg.NewChatTitle) && group.ChannelTitle != msg.NewChatTitle)
						{
							group.ChannelTitle = msg.NewChatTitle;
							groupUpdated = true;
						}
						if (msg.NewChatPhoto != null && msg.NewChatPhoto.Length > 0)
						{
							var biggestPhoto = msg.NewChatPhoto[^1];
							var newBase64 = await _telegramService.GetChannelAvatarBase64ByFileIdAsync(biggestPhoto.FileId);
							if (!string.IsNullOrEmpty(newBase64))
							{
								group.ProfilePictureUrl = newBase64;
								groupUpdated = true;
							}
						}
						else if (msg.DeleteChatPhoto == true)
						{
							group.ProfilePictureUrl = null;
							groupUpdated = true;
						}
						if (groupUpdated)
						{
							await _db.SaveChangesAsync();
						}

						// Б. Авто-реакция на комментарии живых людей
						bool isServiceMessage = IsTelegramServiceMessage(msg);

						if (group.IsActive && group.DeleteServiceMessages && isServiceMessage)
						{
							await TryDeleteServiceMessageAsync(groupId, msg.MessageId, group.ChannelTitle);
						}

						bool isRealUserMessage =
							msg.IsAutomaticForward != true &&
							msg.SenderChat == null &&
							msg.From != null &&
							msg.From.IsBot != true &&
							!isServiceMessage;

						if (group.IsActive && group.AutoReactToMessages && isRealUserMessage)
						{
							await _publishEndpoint.Publish(new TelegramGroupReactionCommand
							{
								ChatId = groupId,
								MessageId = msg.MessageId,
								GroupSettingsId = group.Id,
								GroupTitle = group.ChannelTitle
							});

							_logger.LogInformation($"⏳ [Telegram Group] Сообщение #{msg.MessageId} в группе '{group.ChannelTitle}' поставлено в очередь (задержка 10с).");
						}
					}
				}

				// ===================================================================
				// 2. СЦЕНАРИЙ: Изменение прав или статуса бота в Канале (MyChatMember)
				// ===================================================================
				if (update.Type == UpdateType.MyChatMember && update.MyChatMember != null)
				{
					var chatMember = update.MyChatMember;
					bool isChannel = chatMember.Chat.Type == ChatType.Channel;
					bool isGroup = chatMember.Chat.Type == ChatType.Group || chatMember.Chat.Type == ChatType.Supergroup;

					if (isChannel || isGroup)
					{
						var channelId = chatMember.Chat.Id;
						var channelTitle = chatMember.Chat.Title ?? (isGroup ? "Telegram Группа" : "Telegram Канал");
						var channelUsername = chatMember.Chat.Username;
						var addedByTgUserId = chatMember.From.Id;
						var newStatus = chatMember.NewChatMember.Status;

						if (newStatus == ChatMemberStatus.Administrator &&
							chatMember.NewChatMember is ChatMemberAdministrator adminMember)
						{
							// В группе достаточно статуса админа; в канале нужно право публикации постов
							bool hasRequiredRights = isGroup || adminMember.CanPostMessages;

							var user = await _db.Users
								.Include(u => u.Profile)
								.FirstOrDefaultAsync(u => u.TelegramUserId == addedByTgUserId);

							if (user != null)
							{
								var activeProfile = user.Profile.FirstOrDefault();
								if (activeProfile != null)
								{
									var existingChannel = await _db.TelegramChannelSettings
										.FirstOrDefaultAsync(c => c.ChannelId == channelId);

									if (existingChannel == null)
									{
										var newChannel = new TelegramChannelSettings
										{
											UserId = user.Id,
											ProfileId = activeProfile.Id,
											ChannelId = channelId,
											ChannelTitle = channelTitle,
											ChannelUsername = channelUsername,
											IsGroup = isGroup,
											IsActive = hasRequiredRights,
											AutoReactToMessages = isGroup,
											AllowedReactions = "👍",
											ProfilePictureUrl = await _telegramService.GetChannelAvatarBase64Async(channelId)
										};

										_db.TelegramChannelSettings.Add(newChannel);
										await _db.SaveChangesAsync();

										if (isGroup)
										{
											await SendBotMessageAsync(addedByTgUserId,
												$"✅ <b>Группа «{channelTitle}» успешно подключена!</b>\n\nБот будет автоматически ставить реакции на сообщения участников. Настроить эмодзи можно в личном кабинете CrossChat.");
										}
										else if (hasRequiredRights)
										{
											await SendBotMessageAsync(addedByTgUserId,
												$"✅ <b>Канал «{channelTitle}» успешно подключен!</b>\n\nВсе необходимые права выданы. Вы можете настроить автопостинг в личном кабинете CrossChat.");
										}
										else
										{
											await SendBotMessageAsync(addedByTgUserId,
												$"⚠️ <b>Канал «{channelTitle}» добавлен, но боту НЕ ХВАТАЕТ ПРАВ!</b>\n\nПожалуйста, откройте настройки канала и выдайте боту право: <b>«Публикация сообщений»</b> (Can Post Messages).");
										}
									}
									else
									{
										bool wasActive = existingChannel.IsActive;
										existingChannel.IsGroup = isGroup;
										existingChannel.IsActive = hasRequiredRights;
										existingChannel.ChannelTitle = channelTitle;
										existingChannel.ChannelUsername = channelUsername;

										await _db.SaveChangesAsync();

										if (!isGroup && !wasActive && hasRequiredRights)
										{
											await SendBotMessageAsync(addedByTgUserId,
												$"✅ <b>Права в канале «{channelTitle}» успешно обновлены!</b>\n\nРазрешение на публикацию сообщений получено. Автопостинг снова активен.");
										}
										else if (!isGroup && wasActive && !hasRequiredRights)
										{
											await SendBotMessageAsync(addedByTgUserId,
												$"⚠️ <b>В канале «{channelTitle}» урезаны права бота!</b>\n\nУ бота забрали право на публикацию сообщений. Автопостинг приостановлен до восстановления прав.");
										}
									}
								}
							}
							else
							{
								await SendBotMessageAsync(addedByTgUserId,
									$"⚠️ <b>Бот добавлен в {(isGroup ? "группу" : "канал")} «{channelTitle}», но ваш Telegram-аккаунт еще не привязан к сайту!</b>\n\nСначала зайдите в личный кабинет CrossChat и нажмите «Привязать Telegram».");
							}
						}
						else if (newStatus == ChatMemberStatus.Kicked ||
								 newStatus == ChatMemberStatus.Left ||
								 newStatus == ChatMemberStatus.Member)
						{
							var existingChannel = await _db.TelegramChannelSettings
								.FirstOrDefaultAsync(c => c.ChannelId == channelId);

							if (existingChannel != null)
							{
								if (!existingChannel.IsGroup)
								{
									await PostCleanupHelper.CleanupLinkedPostsAsync(
										_db,
										_googleDriveUploader,
										NetworkType.TelegramChannel,
										existingChannel.Id,
										_logger);
								}

								bool wasGroup = existingChannel.IsGroup;
								_db.TelegramChannelSettings.Remove(existingChannel);
								await _db.SaveChangesAsync();

								await SendBotMessageAsync(addedByTgUserId,
									$"❌ <b>{(wasGroup ? "Группа" : "Канал")} «{channelTitle}» {(wasGroup ? "отсоединена" : "был отсоединен")}.</b>\n\nБот убран из администраторов. Запись удалена с сайта.");
							}
						}
					}
				}

				// ===================================================================
				// 3. СЦЕНАРИЙ: Мгновенное обновление названия или фото Канала (ChannelPost)
				// ===================================================================
				if (update.Type == UpdateType.ChannelPost && update.ChannelPost != null)
				{
					var post = update.ChannelPost;
					var channelId = post.Chat.Id;

					_logger.LogInformation("[TG ChannelPost Debug] Chat={ChatId}, MsgId={MsgId}, Type={Type}", post.Chat.Id, post.MessageId, post.Type);

					// Находим канал в базе данных
					var channel = await _db.TelegramChannelSettings
						.FirstOrDefaultAsync(c => c.ChannelId == channelId);

					if (channel != null)
					{
						bool isUpdated = false;

						// А. МГНОВЕННОЕ ОБНОВЛЕНИЕ НАЗВАНИЯ КАНАЛА
						if (!string.IsNullOrEmpty(post.NewChatTitle) && channel.ChannelTitle != post.NewChatTitle)
						{
							channel.ChannelTitle = post.NewChatTitle;
							isUpdated = true;
							_logger.LogInformation($"[Telegram Webhook] Мгновенно обновлено название канала {channelId}: '{post.NewChatTitle}'");
						}

						// Б. МГНОВЕННОЕ ОБНОВЛЕНИЕ АВАТАРКИ КАНАЛА
						if (post.NewChatPhoto != null && post.NewChatPhoto.Length > 0)
						{
							// Берем самое большое разрешение загруженного фото (последний элемент массива)
							var biggestPhoto = post.NewChatPhoto[^1];

							// Скачиваем аватарку через ваш метод с DownloadFile
							var newBase64 = await _telegramService.GetChannelAvatarBase64ByFileIdAsync(biggestPhoto.FileId);

							if (!string.IsNullOrEmpty(newBase64))
							{
								channel.ProfilePictureUrl = newBase64;
								isUpdated = true;
								_logger.LogInformation($"[Telegram Webhook] Мгновенно обновлена аватарка канала {channelId}");
							}
						}
						// В. МГНОВЕННОЕ УДАЛЕНИЕ АВАТАРКИ КАНАЛА
						else if (post.DeleteChatPhoto == true)
						{
							channel.ProfilePictureUrl = null;
							isUpdated = true;
							_logger.LogInformation($"[Telegram Webhook] Мгновенно удалена аватарка канала {channelId}");
						}

						// Сохраняем изменения в БД
						if (isUpdated)
						{
							await _db.SaveChangesAsync();
						}

						if (channel.IsActive && channel.DeleteServiceMessages && IsTelegramServiceMessage(post))
						{
							await TryDeleteServiceMessageAsync(channelId, post.MessageId, channel.ChannelTitle);
						}
					}
				}

				// ===================================================================
				// 4. СЦЕНАРИЙ: Заявка на вступление в канал (ChatJoinRequest)
				// ===================================================================
				if (update.Type == UpdateType.ChatJoinRequest && update.ChatJoinRequest != null)
				{
					var req = update.ChatJoinRequest;
					var channelId = req.Chat.Id;
					var fromUser = req.From;

					var channel = await _db.TelegramChannelSettings
						.FirstOrDefaultAsync(c => c.ChannelId == channelId);

					if (channel != null && channel.AutoApproveJoinRequests)
					{
						try
						{
							// 1. АВТО-ОДОБРЕНИЕ ЗАЯВКИ ЧЕРЕЗ API
							await _telegramBotClient.ApproveChatJoinRequest(channelId, fromUser.Id);
							_logger.LogInformation($"[Telegram Webhook] ✅ Автоматически одобрена заявка пользователя {fromUser.Id} в канал {channel.ChannelTitle}");

							// 2. ОПОВЕЩЕНИЕ АДМИНА
							if (channel.NotifyOnJoinRequests)
							{
								string userDisplay = !string.IsNullOrEmpty(fromUser.Username)
									? $"@{fromUser.Username}"
									: $"{fromUser.FirstName} {fromUser.LastName}".Trim();

								string adminMessage =
									$"🎉 <b>НОВЫЙ ПОДПИСЧИК В КАНАЛЕ!</b>\n\n" +
									$"<b>Канал:</b> «{channel.ChannelTitle}»\n" +
									$"<b>Пользователь:</b> {userDisplay}\n" +
									$"<b>ID:</b> <code>{fromUser.Id}</code>\n" +
									$"<b>Действие:</b> Заявка автоматически одобрена ✅\n" +
									$"<b>Дата:</b> {DateTimeNow:dd.MM.yyyy HH:mm}";

								// Кнопка для быстрого перехода в профиль пользователя или канал
								InlineKeyboardMarkup? inlineKeyboard = null;
								if (!string.IsNullOrEmpty(fromUser.Username))
								{
									inlineKeyboard = new InlineKeyboardMarkup(new[]
									{
						InlineKeyboardButton.WithUrl("👤 Открыть профиль в Telegram", $"https://t.me/{fromUser.Username}")
					});
								}

								await _telegramService.SendMessageToAdmin(adminMessage, replyMarkup: inlineKeyboard);
							}
						}
						catch (Exception ex)
						{
							_logger.LogError(ex, $"[Telegram Webhook] Ошибка при авто-одобрении заявки пользователя {fromUser.Id}. Возможно, боту не выдано право 'Пригласительные ссылки'.");
						}
					}
				}

				// ===================================================================
				// 5. СЦЕНАРИЙ: Подписчик покинул канал (ChatMember)
				// ===================================================================
				if (update.Type == UpdateType.ChatMember && update.ChatMember != null)
				{
					var chatMemberUpdate = update.ChatMember;

					// Отслеживаем только события в каналах
					if (chatMemberUpdate.Chat.Type == ChatType.Channel)
					{
						var oldStatus = chatMemberUpdate.OldChatMember.Status;
						var newStatus = chatMemberUpdate.NewChatMember.Status;
						var channelId = chatMemberUpdate.Chat.Id;

						// Пользователь был подписчиком/админом и вышел (Left) или был исключен (Kicked)
						if ((oldStatus == ChatMemberStatus.Member || oldStatus == ChatMemberStatus.Administrator) &&
							(newStatus == ChatMemberStatus.Left || newStatus == ChatMemberStatus.Kicked))
						{
							var channel = await _db.TelegramChannelSettings
								.FirstOrDefaultAsync(c => c.ChannelId == channelId);

							if (channel != null && channel.NotifyOnMemberLeft)
							{
								var leftUser = chatMemberUpdate.NewChatMember.User;
								string userDisplay = !string.IsNullOrEmpty(leftUser.Username)
									? $"@{leftUser.Username}"
									: $"{leftUser.FirstName} {leftUser.LastName}".Trim();

								string actionDesc = newStatus == ChatMemberStatus.Kicked ? "Был удален/забанен 🚫" : "Отписался сам 👋";

								string adminMessage =
									$"⚠️ <b>ПОДПИСЧИК ПОКИНУЛ КАНАЛ</b>\n\n" +
									$"<b>Канал:</b> «{channel.ChannelTitle}»\n" +
									$"<b>Пользователь:</b> {userDisplay}\n" +
									$"<b>ID:</b> <code>{leftUser.Id}</code>\n" +
									$"<b>Статус:</b> {actionDesc}\n" +
									$"<b>Дата:</b> {DateTimeNow:dd.MM.yyyy HH:mm}";

								// 🚀 ФОРМИРУЕМ ИНТЕРАКТИВНЫЕ КНОПКИ:
								var baseButtons = new List<InlineKeyboardButton>();
								if (newStatus == ChatMemberStatus.Left)
								{
									baseButtons.Add(InlineKeyboardButton.WithCallbackData(
										"🚫 Забанить",
										$"ban_ch:{channelId}:{leftUser.Id}"));
								}

								var buttonsWithDm = new List<InlineKeyboardButton>(baseButtons);
								string userDirectUrl = !string.IsNullOrEmpty(leftUser.Username)
									? $"https://t.me/{leftUser.Username}"
									: $"tg://user?id={leftUser.Id}";

								buttonsWithDm.Add(InlineKeyboardButton.WithUrl("💬 Написать в ЛС", userDirectUrl));

								try
								{
									await _telegramService.SendMessageToAdmin(adminMessage, replyMarkup: new InlineKeyboardMarkup(buttonsWithDm));
								}
								catch (Exception ex) when (ex.Message.Contains("BUTTON_USER_PRIVACY_RESTRICTED", StringComparison.OrdinalIgnoreCase))
								{
									// У пользователя закрыта приватность для tg://user?id — шлём уведомление без кнопки ЛС, оставляя «Забанить»
									var fallbackMarkup = baseButtons.Any() ? new InlineKeyboardMarkup(baseButtons) : null;
									await _telegramService.SendMessageToAdmin(adminMessage, replyMarkup: fallbackMarkup);
								}
							}
						}
					}
				}
				// ===================================================================
				// 6. СЦЕНАРИЙ: Нажатие инлайн-кнопок админом (CallbackQuery)
				// ===================================================================
				if (update.Type == UpdateType.CallbackQuery && update.CallbackQuery != null)
				{
					var callback = update.CallbackQuery;
					var data = callback.Data ?? "";

					// Обработка кнопки "Забанить в канале" (ban_ch:{channelId}:{userId})
					if (data.StartsWith("ban_ch:"))
					{
						var parts = data.Split(':');
						if (parts.Length == 3 &&
							long.TryParse(parts[1], out var targetChannelId) &&
							long.TryParse(parts[2], out var targetUserId))
						{
							try
							{
								// 1. Безопасность: проверяем, что кнопку нажал реальный владелец этого канала
								var isOwner = await _db.TelegramChannelSettings
									.AnyAsync(c => c.ChannelId == targetChannelId && c.User.TelegramUserId == callback.From.Id);

								if (!isOwner)
								{
									await _telegramBotClient.AnswerCallbackQuery(
										callback.Id,
										"⚠️ У вас нет прав на модерацию этого канала.",
										showAlert: true);
									return Ok();
								}

								// 2. БАНИМ ПОЛЬЗОВАТЕЛЯ В КАНАЛЕ (он больше не сможет войти)
								await _telegramBotClient.BanChatMember(
									chatId: targetChannelId,
									userId: targetUserId);

								_logger.LogInformation($"[Telegram Admin] Админ {callback.From.Id} забанил пользователя {targetUserId} в канале {targetChannelId}");

								// 3. Красивое всплывающее уведомление админу
								await _telegramBotClient.AnswerCallbackQuery(
									callback.Id,
									"✅ Пользователь успешно забанен в канале и не сможет вернуться!",
									showAlert: true);

								// 4. Обновляем разметку сообщения: меняем кнопку бана на статус "✅ Забанен"
								if (callback.Message != null)
								{
									string userDirectUrl = $"tg://user?id={targetUserId}";

									var updatedMarkup = new InlineKeyboardMarkup(new[]
									{
										InlineKeyboardButton.WithCallbackData("✅ Пользователь забанен", "noop"),
										InlineKeyboardButton.WithUrl("💬 Написать в ЛС", userDirectUrl)
									});

									try
									{
										await _telegramBotClient.EditMessageReplyMarkup(
											chatId: callback.Message.Chat.Id,
											messageId: callback.Message.MessageId,
											replyMarkup: updatedMarkup);
									}
									catch (Exception ex) when (ex.Message.Contains("BUTTON_USER_PRIVACY_RESTRICTED", StringComparison.OrdinalIgnoreCase))
									{
										await _telegramBotClient.EditMessageReplyMarkup(
											chatId: callback.Message.Chat.Id,
											messageId: callback.Message.MessageId,
											replyMarkup: new InlineKeyboardMarkup(new[]
											{
												InlineKeyboardButton.WithCallbackData("✅ Пользователь забанен", "noop")
											}));
									}
								}
							}
							catch (Exception ex)
							{
								_logger.LogError(ex, $"[Telegram Admin] Ошибка бана пользователя {targetUserId} в канале {targetChannelId}");

								await _telegramBotClient.AnswerCallbackQuery(
									callback.Id,
									"⚠️ Не удалось забанить пользователя. Проверьте права бота (нужно право «Блокировка пользователей»).",
									showAlert: true);
							}

							return Ok();
						}
					}
					else if (data == "noop")
					{
						// Пустой клик по уже забаненной кнопке
						await _telegramBotClient.AnswerCallbackQuery(callback.Id);
						return Ok();
					}
					else if (data.StartsWith("resume_ai:"))
					{
						var parts = data.Split(':');
						if (parts.Length == 2 && int.TryParse(parts[1], out var targetConversationId))
						{
							try
							{
								// Проверяем, что кнопку нажал именно владелец этого профиля
								var conv = await _db.InboxConversations
									.Include(c => c.Profile)
										.ThenInclude(p => p.User)
									.FirstOrDefaultAsync(c => c.Id == targetConversationId);

								if (conv == null || conv.Profile?.User?.TelegramUserId != callback.From.Id)
								{
									await _telegramBotClient.AnswerCallbackQuery(
										callback.Id,
										"⚠️ Диалог не найден или у вас нет прав на управление им.",
										showAlert: true);
									return Ok();
								}

								await _inboxService.ToggleHumanTakeoverAsync(targetConversationId, false);
								_logger.LogInformation("[Telegram Owner] Владелец {TgId} вернул диалог #{ConvId} под управление ИИ.", callback.From.Id, targetConversationId);

								await _telegramBotClient.AnswerCallbackQuery(
									callback.Id,
									"✅ Готово! ИИ-бот снова отвечает в этом диалоге.",
									showAlert: true);

								if (callback.Message != null)
								{
									var updatedMarkup = new InlineKeyboardMarkup(new[]
									{
										InlineKeyboardButton.WithCallbackData("✅ ИИ-бот снова активен", "noop")
									});

									await _telegramBotClient.EditMessageReplyMarkup(
										chatId: callback.Message.Chat.Id,
										messageId: callback.Message.MessageId,
										replyMarkup: updatedMarkup);
								}
							}
							catch (Exception ex)
							{
								_logger.LogError(ex, "[Telegram Owner] Ошибка при возврате диалога #{ConvId} боту", targetConversationId);
								await _telegramBotClient.AnswerCallbackQuery(
									callback.Id,
									"⚠️ Не удалось включить бота. Попробуйте через Инбокс на сайте.",
									showAlert: true);
							}

							return Ok();
						}
					}
				}

				// ===================================================================
				// 7. СЦЕНАРИЙ: Канал получил голос / буст (ChatBoost)
				// ===================================================================
				if (update.Type == UpdateType.ChatBoost && update.ChatBoost != null)
				{
					var boostUpdate = update.ChatBoost;
					var channelId = boostUpdate.Chat.Id;
					var boost = boostUpdate.Boost;

					var channel = await _db.TelegramChannelSettings
						.FirstOrDefaultAsync(c => c.ChannelId == channelId);

					if (channel != null)
					{
						// 🚀 РАСПАКОВЫВАЕМ USER ИЗ НАСЛЕДНИКОВ ЧЕРЕЗ PATTERN MATCHING:
						Telegram.Bot.Types.User? boosterUser = boost.Source switch
						{
							ChatBoostSourcePremium premium => premium.User,
							ChatBoostSourceGiftCode gift => gift.User,
							ChatBoostSourceGiveaway giveaway => giveaway.User,
							_ => null
						};

						// Определяем источник буста
						string sourceDesc = boost.Source switch
						{
							ChatBoostSourcePremium => "⭐️ Telegram Premium",
							ChatBoostSourceGiftCode => "🎁 Подарочный код (Gift Code)",
							ChatBoostSourceGiveaway => "🎉 Розыгрыш (Giveaway)",
							_ => "Голос за канал"
						};

						string userDisplay = boosterUser != null
							? (!string.IsNullOrEmpty(boosterUser.Username) ? $"@{boosterUser.Username}" : $"{boosterUser.FirstName} {boosterUser.LastName}".Trim())
							: "Участник розыгрыша";

						string expirationText = boost.ExpirationDate.ToString("dd.MM.yyyy HH:mm");

						string adminMessage =
							$"🚀 <b>КАНАЛ ПОЛУЧИЛ БУСТ (ГОЛОС)!</b>\n\n" +
							$"<b>Канал:</b> «{channel.ChannelTitle}»\n" +
							$"<b>От кого:</b> {userDisplay}\n" +
							(boosterUser != null ? $"<b>ID:</b> <code>{boosterUser.Id}</code>\n" : "") +
							$"<b>Источник:</b> {sourceDesc}\n" +
							$"<b>Действует до:</b> {expirationText} UTC\n\n" +
							$"<i>Уровень канала повышен, доступны новые сторис и кастомные эмодзи!</i>";

						// Кнопка перехода к профилю (если есть username)
						InlineKeyboardMarkup? inlineKeyboard = null;
						if (boosterUser != null && !string.IsNullOrEmpty(boosterUser.Username))
						{
							inlineKeyboard = new InlineKeyboardMarkup(new[]
							{
								InlineKeyboardButton.WithUrl("👤 Профиль пользователя", $"https://t.me/{boosterUser.Username}")
							});
						}

						await _telegramService.SendMessageToAdmin(adminMessage, replyMarkup: inlineKeyboard);
						_logger.LogInformation($"[Telegram Boost] Канал {channel.ChannelTitle} получил буст ({sourceDesc}) от {userDisplay}");
					}
				}

				// ===================================================================
				// 8. СЦЕНАРИЙ: Платная реакция-звезда (Telegram Star Reaction)
				// ===================================================================
				// А. ДЛЯ КАНАЛОВ: Telegram присылает именно MessageReactionCount (полный снимок всех реакций на посте)
				if (update.Type == UpdateType.MessageReactionCount && update.MessageReactionCount != null)
				{
					var countUpdate = update.MessageReactionCount;
					var channelId = countUpdate.Chat.Id;
					int messageId = countUpdate.MessageId;

					// Детальный лог, чтобы видеть все реакции, которые реально прислал Telegram
					var reactionsSummary = string.Join(", ", countUpdate.Reactions.Select(r =>
						$"{r.Type.GetType().Name}:{r.TotalCount}"));
					_logger.LogInformation("[Telegram Reactions Debug] Channel={ChannelId}, Msg={MsgId}, Reactions=[{Summary}]",
						channelId, messageId, reactionsSummary);

					var paidReaction = countUpdate.Reactions.FirstOrDefault(r => r.Type is ReactionTypePaid);
					int currentStars = paidReaction?.TotalCount ?? 0;

					if (currentStars > 0)
					{
						var redisDb = _redis.GetDatabase();
						string redisKey = $"tg:paid_stars:{channelId}:{messageId}";

						var prevValue = await redisDb.StringGetAsync(redisKey);
						int previousStars = prevValue.HasValue && int.TryParse(prevValue.ToString(), out var parsed)
							? parsed
							: 0;

						// Уведомляем ТОЛЬКО если количество звёзд реально выросло!
						if (currentStars > previousStars)
						{
							int addedStars = currentStars - previousStars;

							// Сохраняем новое актуальное число звёзд в Redis
							await redisDb.StringSetAsync(redisKey, currentStars);

							var channel = await _db.TelegramChannelSettings
								.FirstOrDefaultAsync(c => c.ChannelId == channelId);

							if (channel != null)
							{
								string postUrl = !string.IsNullOrEmpty(channel.ChannelUsername)
									? $"https://t.me/{channel.ChannelUsername}/{messageId}"
									: "";

								string adminMessage =
									$"⭐ <b>ДОНАТ: ПЛАТНАЯ РЕАКЦИЯ В КАНАЛЕ!</b>\n\n" +
									$"<b>Канал:</b> «{channel.ChannelTitle}»\n" +
									$"<b>Получено сейчас:</b> +{addedStars} ⭐\n" +
									$"<b>Всего звёзд на посте:</b> {currentStars} ⭐\n" +
									$"<b>ID поста:</b> #{messageId}\n" +
									$"<b>Дата:</b> {DateTimeNow:dd.MM.yyyy HH:mm}\n\n" +
									$"<i>Звёзды зачислены на баланс монетизации вашего канала!</i>";

								InlineKeyboardMarkup? inlineKeyboard = null;
								if (!string.IsNullOrEmpty(postUrl))
								{
									inlineKeyboard = new InlineKeyboardMarkup(new[]
									{
										InlineKeyboardButton.WithUrl("🔗 Открыть пост с донатом", postUrl)
									});
								}

								await _telegramService.SendMessageToAdmin(adminMessage, replyMarkup: inlineKeyboard);
								_logger.LogInformation($"[Telegram Star] +{addedStars} звёзд (всего {currentStars}) на посте #{messageId} в канале {channel.ChannelTitle}");
							}
						}
					}
				}
				// Б. ДЛЯ ЛИЧНЫХ ЧАТОВ И ГРУПП (где реакции не анонимны):
				else if (update.Type == UpdateType.MessageReaction && update.MessageReaction != null)
				{
					var reactUpdate = update.MessageReaction;
					var channelId = reactUpdate.Chat.Id;

					bool wasPaidBefore = reactUpdate.OldReaction.Any(r => r is ReactionTypePaid);
					bool isPaidNow = reactUpdate.NewReaction.Any(r => r is ReactionTypePaid);

					// Реагируем только если платная звезда появилась именно сейчас
					if (!wasPaidBefore && isPaidNow)
					{
						var channel = await _db.TelegramChannelSettings
							.FirstOrDefaultAsync(c => c.ChannelId == channelId);

						if (channel != null)
						{
							var senderUser = reactUpdate.User;
							string userDisplay = senderUser != null
								? (!string.IsNullOrEmpty(senderUser.Username) ? $"@{senderUser.Username}" : $"{senderUser.FirstName} {senderUser.LastName}".Trim())
								: "Подписчик";

							int messageId = reactUpdate.MessageId;
							string postUrl = !string.IsNullOrEmpty(channel.ChannelUsername)
								? $"https://t.me/{channel.ChannelUsername}/{messageId}"
								: "";

							string adminMessage =
								$"⭐ <b>ДОНАТ: ПЛАТНАЯ РЕАКЦИЯ!</b>\n\n" +
								$"<b>Канал:</b> «{channel.ChannelTitle}»\n" +
								$"<b>Отправитель:</b> {userDisplay}\n" +
								$"<b>ID поста:</b> #{messageId}\n" +
								$"<b>Дата:</b> {DateTimeNow:dd.MM.yyyy HH:mm}";

							InlineKeyboardMarkup? inlineKeyboard = null;
							if (!string.IsNullOrEmpty(postUrl))
							{
								inlineKeyboard = new InlineKeyboardMarkup(new[]
								{
									InlineKeyboardButton.WithUrl("🔗 Открыть пост с донатом", postUrl)
								});
							}

							await _telegramService.SendMessageToAdmin(adminMessage, replyMarkup: inlineKeyboard);
						}
					}
				}

				// ===================================================================
				// 9. СЦЕНАРИЙ: Покупка платного медиаконтента (PurchasedPaidMedia)
				// ===================================================================
				if (update.Type == UpdateType.PurchasedPaidMedia && update.PurchasedPaidMedia != null)
				{
					var purchase = update.PurchasedPaidMedia;
					var buyer = purchase.From;
					string payload = purchase.PaidMediaPayload ?? "";

					string buyerDisplay = !string.IsNullOrEmpty(buyer.Username)
						? $"@{buyer.Username}"
						: $"{buyer.FirstName} {buyer.LastName}".Trim();

					string adminMessage =
						$"💰 <b>ПОКУПКА ПЛАТНОГО КОНТЕНТА!</b>\n\n" +
						$"<b>Покупатель:</b> {buyerDisplay}\n" +
						$"<b>ID покупателя:</b> <code>{buyer.Id}</code>\n" +
						$"<b>Payload:</b> <code>{payload}</code>\n" +
						$"<b>Дата:</b> {DateTimeNow:dd.MM.yyyy HH:mm}\n\n" +
						$"<i>Платный пост успешно оплачен и открыт пользователю!</i>";

					await _telegramService.SendMessageToAdmin(adminMessage);
					_logger.LogInformation($"[Telegram Paid Media] Пользователь {buyerDisplay} приобрел платный контент.");
				}

				// ===================================================================
				// 10. СЦЕНАРИЙ: Подключение/обновление/отключение Секретаря (BusinessConnection)
				// ===================================================================
				if (update.Type == UpdateType.BusinessConnection && update.BusinessConnection != null)
				{
					var conn = update.BusinessConnection;
					long tgAccountId = conn.User.Id;
					bool canReply = conn.Rights?.CanReply ?? false;

					var existing = await _db.TelegramSecretarySettings
						.FirstOrDefaultAsync(s => s.TelegramUserId == tgAccountId);

					if (existing != null)
					{
						existing.BusinessConnectionId = conn.IsEnabled ? conn.Id : null;
						existing.IsActive = conn.IsEnabled;
						existing.CanReply = canReply;
						existing.Username = conn.User.Username ?? existing.Username;
						existing.FullName = $"{conn.User.FirstName} {conn.User.LastName}".Trim();
						await _db.SaveChangesAsync();

						_logger.LogInformation("🤖 [TG Secretary] Подключение для @{User} ({Id}) обновлено: Enabled={En}, CanReply={Can}",
							existing.Username, tgAccountId, conn.IsEnabled, canReply);
						return Ok();
					}

					// Новый аккаунт: ищем в Redis по /start sec_xxxx
					var redisDb = _redis.GetDatabase();
					var readyJson = await redisDb.StringGetAsync($"tg_sec_ready:{tgAccountId}");

					int ownerUserId = 0;
					int targetProfileId = 0;

					if (readyJson.HasValue)
					{
						try
						{
							using var doc = JsonDocument.Parse(readyJson.ToString());
							ownerUserId = doc.RootElement.GetProperty("UserId").GetInt32();
							targetProfileId = doc.RootElement.GetProperty("ProfileId").GetInt32();
						}
						catch { }
					}
					else
					{
						// Фоллбэк: если пользователь привязал свой же основной аккаунт с User.TelegramUserId
						var ownerUser = await _db.Users.Include(u => u.Profile).FirstOrDefaultAsync(u => u.TelegramUserId == tgAccountId);
						if (ownerUser != null && ownerUser.Profile.Any())
						{
							ownerUserId = ownerUser.Id;
							targetProfileId = ownerUser.Profile.First().Id;
						}
					}

					if (ownerUserId > 0 && targetProfileId > 0)
					{
						var newSec = new TelegramSecretarySettings
						{
							UserId = ownerUserId,
							ProfileId = targetProfileId,
							BusinessConnectionId = conn.Id,
							TelegramUserId = tgAccountId,
							Username = conn.User.Username,
							FullName = $"{conn.User.FirstName} {conn.User.LastName}".Trim(),
							IsActive = conn.IsEnabled,
							CanReply = canReply
						};

						_db.TelegramSecretarySettings.Add(newSec);
						await _db.SaveChangesAsync();
						await redisDb.KeyDeleteAsync($"tg_sec_ready:{tgAccountId}");

						await SendBotMessageAsync(conn.UserChatId,
							$"✅ <b>Секретарь успешно подключён к профилю CrossChat!</b>\n\nНастройте промпт и включайте/выключайте ответы в личном кабинете.");

						_logger.LogInformation("🎉 [TG Secretary] Создан новый секретарь для @{User} (ProfileId={ProfileId})",
							newSec.Username ?? tgAccountId.ToString(), targetProfileId);
					}
					else
					{
						await SendBotMessageAsync(conn.UserChatId,
							"⚠️ <b>Не найдена привязка к профилю CrossChat.</b>\n\nСначала откройте профиль на сайте → нажмите «+» у «Telegram (Секретарь в ЛС)» → перейдите по ссылке Шага 1.");
					}

					return Ok();
				}

				// ===================================================================
				// 11. СЦЕНАРИЙ: Сообщения в личку через Секретаря (Инбокс + ИИ)
				// ===================================================================
				if (update.Type == UpdateType.BusinessMessage && update.BusinessMessage != null)
				{
					var msg = update.BusinessMessage;
					if (string.IsNullOrEmpty(msg.BusinessConnectionId) || msg.From == null || msg.From.IsBot)
						return Ok();

					var sec = await _db.TelegramSecretarySettings
						.AsNoTracking()
						.FirstOrDefaultAsync(s => s.BusinessConnectionId == msg.BusinessConnectionId);

					if (sec == null) return Ok();

					string? tgFileId = null;
					string? tgMediaType = null;

					if (msg.Photo != null && msg.Photo.Length > 0)
					{
						tgFileId = msg.Photo[^1].FileId;
						tgMediaType = "image";
					}
					else if (msg.Video != null)
					{
						tgFileId = msg.Video.FileId;
						tgMediaType = "video";
					}
					else if (msg.VideoNote != null)
					{
						tgFileId = msg.VideoNote.FileId;
						tgMediaType = "video";
					}
					else if (msg.Voice != null)
					{
						tgFileId = msg.Voice.FileId;
						tgMediaType = "audio";
					}
					else if (msg.Audio != null)
					{
						tgFileId = msg.Audio.FileId;
						tgMediaType = "audio";
					}

					string? mediaUrlForInbox = !string.IsNullOrEmpty(tgFileId) ? $"tg_file:{tgFileId}" : null;

					string incomingText = !string.IsNullOrWhiteSpace(msg.Text) ? msg.Text.Trim()
						: !string.IsNullOrWhiteSpace(msg.Caption) ? msg.Caption.Trim()
						: tgMediaType == "image" ? "📷 Фотография"
						: tgMediaType == "audio" ? "🎙️ Голосовое сообщение"
						: tgMediaType == "video" ? "🎬 Видеозапись"
						: msg.Sticker != null ? "[Стикер]"
						: "[Вложение]";

					long chatId = msg.Chat.Id;
					string externalUserId = chatId.ToString();
					string externalMsgId = $"tg_sec:{sec.Id}:{msg.MessageId}";

					// Имя и username берём строго из msg.Chat (это всегда собеседник, даже если первым ответил владелец)
					string? clientUsername = msg.Chat.Username;
					string displayName = !string.IsNullOrWhiteSpace($"{msg.Chat.FirstName} {msg.Chat.LastName}".Trim())
						? $"{msg.Chat.FirstName} {msg.Chat.LastName}".Trim()
						: (!string.IsNullOrEmpty(clientUsername) ? $"@{clientUsername}" : $"User {chatId}");

					var conv = await _inboxService.GetOrCreateConversationAsync(
						sec.ProfileId,
						(int)NetworkType.TelegramSecretary,
						sec.Id,
						externalUserId,
						clientUsername,
						displayName,
						null);

					// Если написал сам владелец аккаунта с телефона -> пишем в Инбокс + пауза ИИ на 2 часа!
					if (msg.From.Id == sec.TelegramUserId)
					{
						await _inboxService.SaveEchoMessageAsync(
							(int)NetworkType.TelegramSecretary,
							sec.Id.ToString(),
							externalUserId,
							externalMsgId,
							incomingText,
							mediaUrlForInbox,
							tgMediaType);

						_logger.LogInformation("[TG Secretary] 👤 Ответ владельца с телефона сохранён в Инбокс #{ConvId}. ИИ на паузе 2ч.", conv.Id);
						return Ok();
					}

					// Входящее от собеседника -> всегда сохраняем в Инбокс и пушим в браузер!
					await _inboxService.SaveIncomingMessageAsync(conv.Id, externalMsgId, incomingText, mediaUrlForInbox, tgMediaType);

					if (!sec.IsActive || !sec.CanReply) return Ok();

					int delaySeconds = Random.Shared.Next(18, 31); // Естественный разброс 18–30 сек
					var redisDb = _redis.GetDatabase();
					var targetTimeKey = $"debounce:target_time:tg_sec:{sec.Id}:{chatId}";
					var activeTimerKey = $"debounce:timer_active:tg_sec:{sec.Id}:{chatId}";

					await redisDb.StringSetAsync(targetTimeKey, DateTime.UtcNow.AddSeconds(delaySeconds).Ticks.ToString(), TimeSpan.FromMinutes(10));
					bool isFirst = await redisDb.StringSetAsync(activeTimerKey, "1", TimeSpan.FromMinutes(10), When.NotExists);

					if (isFirst)
					{
						await _messageScheduler.SchedulePublish(
							DateTime.UtcNow.AddSeconds(delaySeconds),
							new TelegramSecretaryReplyCommand
							{
								ConversationId = conv.Id,
								SecretarySettingsId = sec.Id,
								BusinessConnectionId = msg.BusinessConnectionId,
								ChatId = chatId,
								SenderName = displayName,
								TriggerMessageId = msg.MessageId
							});

						_logger.LogInformation("[TG Secretary] ⏳ Входящее от {User} в чате {ChatId} (дебаунс {Sec}с).", displayName, chatId, delaySeconds);
					}

					return Ok();
				}

				// ===================================================================
				// 12. СЦЕНАРИЙ: Редактирование и удаление сообщений в личке Секретаря
				// ===================================================================
				if (update.Type == UpdateType.EditedBusinessMessage && update.EditedBusinessMessage != null)
				{
					var edited = update.EditedBusinessMessage;
					if (!string.IsNullOrEmpty(edited.BusinessConnectionId))
					{
						var sec = await _db.TelegramSecretarySettings
							.AsNoTracking()
							.FirstOrDefaultAsync(s => s.BusinessConnectionId == edited.BusinessConnectionId);

						string? newText = edited.Text ?? edited.Caption;
						if (sec != null && !string.IsNullOrWhiteSpace(newText))
						{
							string extMsgId = $"tg_sec:{sec.Id}:{edited.MessageId}";
							await _db.InboxMessages
								.Where(m => m.ExternalMessageId == extMsgId)
								.ExecuteUpdateAsync(s => s.SetProperty(m => m.Text, newText.Trim()));
						}
					}
					return Ok();
				}

				if (update.Type == UpdateType.DeletedBusinessMessages && update.DeletedBusinessMessages != null)
				{
					var deleted = update.DeletedBusinessMessages;
					if (!string.IsNullOrEmpty(deleted.BusinessConnectionId))
					{
						var sec = await _db.TelegramSecretarySettings
							.AsNoTracking()
							.FirstOrDefaultAsync(s => s.BusinessConnectionId == deleted.BusinessConnectionId);

						if (sec != null && deleted.MessageIds != null)
						{
							foreach (var delMsgId in deleted.MessageIds)
							{
								await _inboxService.DeleteMessageByExternalIdAsync($"tg_sec:{sec.Id}:{delMsgId}");
							}
						}
					}
					return Ok();
				}
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Ошибка при обработке вебхука системного Telegram бота");
			}

			return Ok();
		}

		// Вспомогательный метод отправки сообщений в ЛС через системного бота
		private async Task SendBotMessageAsync(long tgUserId, string textHtml)
		{
			try
			{
				await _telegramBotClient.SendMessage(tgUserId, textHtml, parseMode: ParseMode.Html);
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, $"Не удалось отправить ЛС пользователю {tgUserId} в Telegram");
			}
		}

		private static bool IsTelegramServiceMessage(Message msg)
		{
			bool isKnownService =
				(msg.NewChatMembers != null && msg.NewChatMembers.Length > 0) ||
				msg.LeftChatMember != null ||
				!string.IsNullOrEmpty(msg.NewChatTitle) ||
				(msg.NewChatPhoto != null && msg.NewChatPhoto.Length > 0) ||
				msg.DeleteChatPhoto == true ||
				msg.PinnedMessage != null ||
				msg.GroupChatCreated == true ||
				msg.SupergroupChatCreated == true ||
				msg.ChannelChatCreated == true ||
				msg.VideoChatStarted != null ||
				msg.VideoChatEnded != null ||
				msg.VideoChatScheduled != null ||
				msg.VideoChatParticipantsInvited != null ||
				msg.MessageAutoDeleteTimerChanged != null;

			if (isKnownService) return true;

			// Если в сообщении нет НИ ОДНОГО вида контента — значит это новое/неизвестное системное уведомление Telegram
			bool hasAnyContent =
				!string.IsNullOrEmpty(msg.Text) ||
				!string.IsNullOrEmpty(msg.Caption) ||
				msg.Photo != null ||
				msg.Video != null ||
				msg.Animation != null ||
				msg.Audio != null ||
				msg.Document != null ||
				msg.Sticker != null ||
				msg.Voice != null ||
				msg.VideoNote != null ||
				msg.Poll != null ||
				msg.Dice != null ||
				msg.Location != null ||
				msg.Venue != null ||
				msg.Contact != null ||
				msg.Game != null ||
				msg.Invoice != null ||
				msg.Story != null ||
				msg.PaidMedia != null ||
				msg.ForwardOrigin != null;

			return !hasAnyContent;
		}

		private async Task TryDeleteServiceMessageAsync(long chatId, int messageId, string chatTitle)
		{
			try
			{
				await _telegramBotClient.DeleteMessage(chatId: chatId, messageId: messageId);
				_logger.LogInformation($"🧹 [Telegram Cleaner] Удалено системное сообщение #{messageId} в '{chatTitle}'");
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, $"⚠️ [Telegram Cleaner] Не удалось удалить системное сообщение #{messageId} в '{chatTitle}'. Проверьте право бота «Удаление сообщений».");
			}
		}
	}
}