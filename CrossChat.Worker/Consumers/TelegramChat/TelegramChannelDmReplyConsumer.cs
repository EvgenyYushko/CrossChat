using System.Globalization;
using System.Net;
using System.Text;
using CrossChat.Data;
using CrossChat.Data.Entities;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Interfaces.Google;
using CrossChat.Integrations.Models;
using CrossChat.Integrations.Models.Site;
using CrossChat.Integrations.Services;
using CrossChat.Worker.Contracts;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using static CrossChat.Integrations.Helpers.TimeZoneHelper;

namespace CrossChat.Worker.Consumers.TelegramChat;

public class TelegramChannelDmReplyDefinition : ConsumerDefinition<TelegramChannelDmReplyConsumer>
{
	public TelegramChannelDmReplyDefinition()
	{
		EndpointName = "telegram-channel-dm-reply-queue";
		ConcurrentMessageLimit = 4;
	}

	protected override void ConfigureConsumer(
		IReceiveEndpointConfigurator endpointConfigurator,
		IConsumerConfigurator<TelegramChannelDmReplyConsumer> consumerConfigurator)
	{
		endpointConfigurator.UseConcurrencyLimit(4);
		endpointConfigurator.UseMessageRetry(r => r.Interval(2, 1000));
	}
}

public class TelegramChannelDmReplyConsumer : IConsumer<TelegramChannelDmReplyCommand>
{
	private readonly ILogger<TelegramChannelDmReplyConsumer> _logger;
	private readonly AppDbContext _db;
	private readonly ITelegramBotClient _botClient;
	private readonly ITelegramService _telegramService;
	private readonly IInboxService _inboxService;
	private readonly IGeminiDecisionService _decisionService;
	private readonly IAiService _aiService;
	private readonly IGoogleDriveUploader _googleDriveUploader;
	private readonly SiteSettings _siteSettings;
	private readonly IDatabase _redis;
	private const string MemorySectionMarker = "MEMORY FACTS (LEARNED FROM CONVERSATION):";

	public TelegramChannelDmReplyConsumer(
		ILogger<TelegramChannelDmReplyConsumer> logger,
		AppDbContext db,
		ITelegramBotClient botClient,
		ITelegramService telegramService,
		IInboxService inboxService,
		IGeminiDecisionService decisionService,
		IAiService aiService,
		IConnectionMultiplexer redisMux,
		IGoogleDriveUploader googleDriveUploader,
		SiteSettings siteSettings
	)
	{
		_logger = logger;
		_db = db;
		_botClient = botClient;
		_telegramService = telegramService;
		_inboxService = inboxService;
		_decisionService = decisionService;
		_aiService = aiService;
		_googleDriveUploader = googleDriveUploader;
		_siteSettings = siteSettings;
		_redis = redisMux.GetDatabase();
	}

	public async Task Consume(ConsumeContext<TelegramChannelDmReplyCommand> context)
	{
		var msg = context.Message;

		var targetTimeKey = $"debounce:target_time:tg_dm:{msg.ChannelSettingsId}:{msg.TopicId}";
		var activeTimerKey = $"debounce:timer_active:tg_dm:{msg.ChannelSettingsId}:{msg.TopicId}";

		var storedTicks = await _redis.StringGetAsync(targetTimeKey);
		if (storedTicks.HasValue && long.TryParse(storedTicks, out long ticks))
		{
			var targetTimeUtc = new DateTime(ticks, DateTimeKind.Utc);
			var remaining = targetTimeUtc - DateTime.UtcNow;

			if (remaining > TimeSpan.FromSeconds(1.5))
			{
				_logger.LogInformation("[TG Channel DM] ⏳ Пользователь {User} еще пишет (топик {TopicId}). Ждём {Sec:F0}с...",
					msg.SenderName, msg.TopicId, remaining.TotalSeconds);
				await context.SchedulePublish(remaining, msg);
				return;
			}
		}

		await _redis.KeyDeleteAsync(targetTimeKey);
		await _redis.KeyDeleteAsync(activeTimerKey);

		var busyKey = $"lock:dialog_busy:tg_dm:{msg.ChannelSettingsId}:{msg.TopicId}";
		if (!await _redis.StringSetAsync(busyKey, "1", TimeSpan.FromSeconds(120), When.NotExists))
		{
			await context.SchedulePublish(TimeSpan.FromSeconds(5), msg);
			return;
		}

		try
		{
			var channel = await _db.TelegramChannelSettings
				.AsNoTracking()
				.FirstOrDefaultAsync(c => c.Id == msg.ChannelSettingsId, context.CancellationToken);

			if (channel == null || !channel.IsActive || !channel.IsDirectMessagesEnabled)
				return;

			var conv = await _db.InboxConversations
				.AsNoTracking()
				.FirstOrDefaultAsync(c => c.Id == msg.ConversationId, context.CancellationToken);

			if (conv == null) return;

			// 1. Проверка Human Takeover из Инбокса
			if (conv.IsHumanTakeover)
			{
				if (conv.HumanTakeoverUntil.HasValue && conv.HumanTakeoverUntil.Value > DateTime.UtcNow)
				{
					_logger.LogInformation("[TG Channel DM] 👤 Диалог #{ConvId} перехвачен менеджером до {Until:HH:mm} UTC. Бот молчит.",
						conv.Id, conv.HumanTakeoverUntil.Value);
					return;
				}
				else if (!conv.HumanTakeoverUntil.HasValue)
				{
					_logger.LogInformation("[TG Channel DM] 👤 Диалог #{ConvId} в ручном режиме. Бот молчит.", conv.Id);
					return;
				}
				else
				{
					await _inboxService.ToggleHumanTakeoverAsync(conv.Id, false);
				}
			}

			// 1Б. Проверка суточного лимита ответов бота (за последние 24 часа)
			var dayAgoUtc = DateTime.UtcNow.AddDays(-1);
			int todayBotReplies = await _db.InboxMessages
				.AsNoTracking()
				.CountAsync(m => m.ConversationId == conv.Id &&
								 !m.IsIncoming &&
								 m.IsSentByBot &&
								 m.CreatedAtUtc >= dayAgoUtc, context.CancellationToken);

			if (channel.MaxAnswerMessagesCount <= 0 || todayBotReplies >= channel.MaxAnswerMessagesCount)
			{
				_logger.LogInformation("⏳ [TG Channel DM] Диалог #{ConvId} ({User}) исчерпал суточный лимит ответов: {Today}/{Max}. Бот на паузе до завтра.",
					conv.Id, msg.SenderName, todayBotReplies, channel.MaxAnswerMessagesCount);
				return;
			}

			bool isLastMessageForToday = (todayBotReplies == channel.MaxAnswerMessagesCount - 1);

			// 2. Загружаем историю переписки из БД Инбокса (последние 15 сообщений)
			var recentMessages = await _db.InboxMessages
				.AsNoTracking()
				.Where(m => m.ConversationId == conv.Id)
				.OrderByDescending(m => m.CreatedAtUtc)
				.Take(15)
				.ToListAsync(context.CancellationToken);

			recentMessages.Reverse();

			if (recentMessages.Count == 0 || !recentMessages[^1].IsIncoming)
				return;

			// 2Б. Формируем историю с распознаванием входящих фото, видео и голосовых
			var chatHistory = new List<AiRequest>();
			foreach (var m in recentMessages)
			{
				string msgText = m.Text ?? string.Empty;

				if (m.IsIncoming && !string.IsNullOrEmpty(m.MediaUrl) && m.MediaUrl.StartsWith("tg_file:", StringComparison.Ordinal))
				{
					string mediaDesc = await ResolveOrAnalyzeTelegramMediaAsync(m, channel, context.CancellationToken);
					bool isPlainLabel = msgText is "📷 Фотография" or "🎬 Видеозапись" or "🎙️ Голосовое сообщение";
					msgText = isPlainLabel ? mediaDesc : $"{mediaDesc} | Caption: {msgText}";
				}

				chatHistory.Add(new AiRequest
				{
					Role = m.IsIncoming ? "user" : "model",
					Text = string.IsNullOrWhiteSpace(msgText) ? "[Empty message]" : msgText
				});
			}

			int unreadUserMsgsCount = 0;
			for (int i = recentMessages.Count - 1; i >= 0; i--)
			{
				if (recentMessages[i].IsIncoming) unreadUserMsgsCount++;
				else break;
			}

			int targetMessageId = msg.TriggerMessageId;
			var lastExtId = recentMessages[^1].ExternalMessageId;
			if (!string.IsNullOrEmpty(lastExtId))
			{
				var lastPart = lastExtId.Split(':').LastOrDefault();
				if (int.TryParse(lastPart, out int parsedMsgId))
					targetMessageId = parsedMsgId;
			}

			// 3. Подготовка категорий Медиатеки для Decision 2 (если включена)
			List<MediaCategoryPromptOption>? mediaCategoryOptions = null;
			List<TelegramChannelMediaItem> availableGalleryItems = new();
			HashSet<int> sentMediaIds = new();
			int totalGalleryCount = 0;

			if (channel.IsAutoMediaEnabled)
			{
				var botCategories = await _db.TelegramChannelMediaCategories
					.AsNoTracking()
					.Where(c => c.TelegramChannelSettingsId == channel.Id)
					.ToListAsync(context.CancellationToken);

				var allItems = await _db.TelegramChannelMediaItems
					.AsNoTracking()
					.Where(i => i.TelegramChannelSettingsId == channel.Id)
					.ToListAsync(context.CancellationToken);

				totalGalleryCount = allItems.Count;

				if (totalGalleryCount > 0)
				{
					sentMediaIds = (await _db.TelegramChannelSentMedias
						.AsNoTracking()
						.Where(s => s.ConversationId == conv.Id)
						.Select(s => s.MediaItemId)
						.ToListAsync(context.CancellationToken))
						.ToHashSet();

					availableGalleryItems = allItems
						.Where(i => !sentMediaIds.Contains(i.Id))
						.ToList();

					if (availableGalleryItems.Count > 0)
					{
						mediaCategoryOptions = botCategories
							.Where(c => allItems.Any(i => i.CategoryId == c.Id))
							.Select(c => new MediaCategoryPromptOption
							{
								Id = c.Id,
								Name = c.Name,
								Description = c.Description,
								IsDefault = c.IsDefault
							})
							.ToList();
					}
				}
			}

			// Оценка через Gemini Decision 2 -> 1
			var transcript = new StringBuilder();
			foreach (var h in chatHistory)
			{
				transcript.AppendLine($"{(h.Role == "model" ? "[Assistant]" : "[User]")}: {h.Text}");
			}

			var decision = await _decisionService.EvaluateDirectReplyAsync(
				transcript.ToString(),
				context.CancellationToken,
				mediaCategoryOptions);

			TelegramChannelMediaItem? selectedMediaToSend = null;
			string? selectedMediaCategoryName = null;
			var mediaCooldownKey = $"media:cooldown:tg_dm:{channel.Id}:{conv.Id}";
			bool shouldExtractPersonalFact = false;

			if (decision.IsSuccess)
			{
				_logger.LogInformation("🧠 [{Model}] TG Channel '{Channel}' | {User}: Ответ={R:P0} | Спам={S:P0} | Человек={H:P0} | Факт={F:P0} | Медиа={M:P0} | {Ms}мс",
					decision.ModelName ?? "Decision", channel.ChannelTitle, msg.SenderName,
					decision.NeedsReplyProb, decision.IsSpamProb, decision.NeedsHumanProb, decision.ContainsPersonalFactProb, decision.WantsMediaProb, decision.ElapsedMs);

				if (decision.IsSpamProb >= 0.85)
				{
					_logger.LogInformation("🚫 [TG Channel DM] Спам от {User} в канале '{Channel}' — игнорируем.", msg.SenderName, channel.ChannelTitle);
					return;
				}

				shouldExtractPersonalFact = decision.ContainsPersonalFactProb >= 0.25;

				if (decision.NeedsHumanProb >= 0.75)
				{
					await _inboxService.ToggleHumanTakeoverAsync(conv.Id, true);

					string lastText = chatHistory.LastOrDefault(m => m.Role == "user")?.Text ?? "[Сообщение]";
					string notifyText =
						$"🙋 <b>ДИАЛОГ В TELEGRAM-КАНАЛЕ ТРЕБУЕТ ВЛАДЕЛЬЦА!</b>\n\n" +
						$"<b>Канал:</b> «{WebUtility.HtmlEncode(channel.ChannelTitle)}»\n" +
						$"<b>От кого:</b> {WebUtility.HtmlEncode(msg.SenderName)}\n" +
						$"<b>Сообщение:</b> «{WebUtility.HtmlEncode(lastText)}»\n\n" +
						$"⏸ <i>ИИ поставлен на паузу на 2 часа. Можете ответить в Инбоксе или прямо в Telegram.</i>";

					var inlineKeyboard = new InlineKeyboardMarkup(new[]
					{
					InlineKeyboardButton.WithCallbackData("🤖 Вернуть диалог боту", $"resume_ai:{conv.Id}")
				});

					try { await _telegramService.SendMessageToAdmin(notifyText, inlineKeyboard); } catch { }
					return;
				}

				// Выбор фото/видео из Медиатеки (без аудио, как ты просил)
				if (availableGalleryItems.Count > 0 && decision.WantsMediaProb >= 0.62)
				{
					bool isMediaOnCooldown = await _redis.KeyExistsAsync(mediaCooldownKey);
					if (isMediaOnCooldown && decision.WantsMediaProb < 0.90)
					{
						_logger.LogInformation("⏳ [TG Media Cooldown] Недавно уже отправляли медиа {User} ({Prob:P0}) — пропускаем.",
							msg.SenderName, decision.WantsMediaProb);
					}
					else
					{
						int? targetCategoryId = null;

						var bestCat = decision.MediaCategoryProbs
							.Where(kv => kv.Value >= 0.55)
							.OrderByDescending(kv => kv.Value)
							.FirstOrDefault();

						if (bestCat.Key > 0)
						{
							var itemsInBest = availableGalleryItems.Where(i => i.CategoryId == bestCat.Key).ToList();
							if (itemsInBest.Count > 0)
							{
								targetCategoryId = bestCat.Key;
								selectedMediaToSend = itemsInBest[Random.Shared.Next(itemsInBest.Count)];
							}
						}

						if (selectedMediaToSend == null)
						{
							var defaultCat = mediaCategoryOptions?.FirstOrDefault(c => c.IsDefault);
							if (defaultCat != null)
							{
								var itemsInDefault = availableGalleryItems.Where(i => i.CategoryId == defaultCat.Id).ToList();
								if (itemsInDefault.Count > 0)
								{
									targetCategoryId = defaultCat.Id;
									selectedMediaToSend = itemsInDefault[Random.Shared.Next(itemsInDefault.Count)];
								}
							}
						}

						if (selectedMediaToSend != null)
						{
							selectedMediaCategoryName = mediaCategoryOptions?.FirstOrDefault(c => c.Id == targetCategoryId)?.Name ?? "Общее";
							_logger.LogInformation("🖼️ [TG Channel DM] Выбрано {Type} из «{Cat}» ({Prob:P0}).",
								selectedMediaToSend.MediaType, selectedMediaCategoryName, decision.WantsMediaProb);
						}
					}
				}

				if (decision.NeedsReplyProb < 0.45 && selectedMediaToSend == null && !isLastMessageForToday)
				{
					_logger.LogInformation("💬 [TG Channel DM] Ответ не требуется ({Prob:P0}).", decision.NeedsReplyProb);
					if (channel.AutoReactToMessages)
					{
						await TrySendRandomReactionAsync(
							msg.DirectChatId,
							targetMessageId,
							channel.AllowedReactions,
							msg.SenderName,
							context.CancellationToken);
					}
					
					return;
				}
			}

			// 4. Выбор этапного промпта (по нашим ответам!)
			int dbOutgoingCount = await _db.InboxMessages
				.AsNoTracking()
				.CountAsync(m => m.ConversationId == conv.Id && !m.IsIncoming, context.CancellationToken);

			int totalOutgoingInDialog = Math.Max(conv.TotalOutgoingMessagesCount, dbOutgoingCount);

			string basePrompt = !string.IsNullOrWhiteSpace(channel.DirectMessagesPrompt)
				? channel.DirectMessagesPrompt
				: "Ты ассистент Telegram-канала. Отвечай живо, дружелюбно и кратко на языке собеседника.";

			string systemPrompt = basePrompt;
			string stageLabel = "Этап 1 (Базовый)";
			int activeThreshold = -1;

			if (!string.IsNullOrWhiteSpace(channel.DirectMessagesPromptStage2) &&
				channel.DirectMessagesStage2After > 0 &&
				totalOutgoingInDialog >= channel.DirectMessagesStage2After &&
				channel.DirectMessagesStage2After >= activeThreshold)
			{
				systemPrompt = channel.DirectMessagesPromptStage2;
				activeThreshold = channel.DirectMessagesStage2After;
				stageLabel = $"Этап 2 (≥{channel.DirectMessagesStage2After})";
			}

			if (!string.IsNullOrWhiteSpace(channel.DirectMessagesPromptStage3) &&
				channel.DirectMessagesStage3After > 0 &&
				totalOutgoingInDialog >= channel.DirectMessagesStage3After &&
				channel.DirectMessagesStage3After >= activeThreshold)
			{
				systemPrompt = channel.DirectMessagesPromptStage3;
				activeThreshold = channel.DirectMessagesStage3After;
				stageLabel = $"Этап 3 (≥{channel.DirectMessagesStage3After})";
			}

			var localNow = DateTimeNow;
			systemPrompt += $"\n\nINTERLOCUTOR NAME: {msg.SenderName}.";
			systemPrompt += $"\nCURRENT LOCAL TIME: {localNow.ToString("dddd, MMM d, yyyy, HH:mm", CultureInfo.InvariantCulture)}.";

			var contextRedisKey = $"tg_dm:user_context:{channel.Id}:{conv.Id}";
			string? savedMemory = await _redis.StringGetAsync(contextRedisKey);

			if (string.IsNullOrEmpty(savedMemory) && !string.IsNullOrWhiteSpace(conv.AiContext))
			{
				savedMemory = conv.AiContext;
				await _redis.StringSetAsync(contextRedisKey, savedMemory, TimeSpan.FromHours(24));
			}

			if (!string.IsNullOrWhiteSpace(savedMemory))
			{
				systemPrompt += $"\n\n{savedMemory}\n" +
					"Keep these remembered facts and small personal details in mind—subtly weave something relevant in naturally when it fits (never list facts robotically).";
			}

			if (selectedMediaToSend != null)
			{
				string mediaLabel = selectedMediaToSend.MediaType == "video" ? "short video" : "photo";
				systemPrompt +=
					$"\n\nNote for this reply (do NOT print any tags or brackets like [MEDIA] in your message): " +
					$"Right after this text message, your {mediaLabel} (category: '{selectedMediaCategoryName}') will be sent automatically. " +
					"Write 1 natural sentence accompanying it (and do NOT say you cannot send photos or videos).";
			}
			else if (channel.IsAutoMediaEnabled && totalGalleryCount > 0 && availableGalleryItems.Count == 0)
			{
				systemPrompt +=
					"\n\nNote for this reply (do NOT print any tags or brackets): " +
					"All available gallery photos/videos have already been sent to this user. " +
					"Do NOT promise to send a new photo or video right now.";
			}

			if (isLastMessageForToday)
			{
				string farewellInstruction = !string.IsNullOrWhiteSpace(channel.DailyLimitPrompt)
					? channel.DailyLimitPrompt
					: "Это твой последний ответ на сегодня, так как дневной лимит сообщений исчерпан. Обязательно ответь на вопрос собеседника, но в конце мягко и естественно попрощайся до завтра в своем стиле. Будь краткой и теплой. Отвечай строго на языке собеседника!";

				systemPrompt += $"\n\n{farewellInstruction}";
			}

			_logger.LogInformation("🤖 [TG Channel DM] {User} | Наших ответов всего: {Total} | {Stage} | За сутки: {Today}/{Max} | Финал: {IsLast}",
				msg.SenderName, totalOutgoingInDialog, stageLabel, todayBotReplies + 1, channel.MaxAnswerMessagesCount, isLastMessageForToday);

			var aiResult = await _aiService.GetAnswerWithUsageAsync(systemPrompt, chatHistory, null);
			string replyText = (aiResult?.Text ?? string.Empty).Trim();

			if (string.IsNullOrWhiteSpace(replyText))
			{
				_logger.LogWarning("⚠️ [TG Channel DM] ИИ вернул пустой ответ для {User}.", msg.SenderName);
				return;
			}

			if (replyText.Length > 4000) replyText = replyText.Substring(0, 4000);

			if (channel.AutoReactToMessages && Random.Shared.Next(100) < 50)
			{
				await TrySendRandomReactionAsync(
					msg.DirectChatId,
					targetMessageId,
					channel.AllowedReactions,
					msg.SenderName,
					context.CancellationToken);
			}

			// 5. Отправка текстового ответа в топик
			await _botClient.SendMessage(
				chatId: msg.DirectChatId,
				text: replyText,
				parseMode: ParseMode.None,
				directMessagesTopicId: msg.TopicId,
				cancellationToken: context.CancellationToken);

			await _inboxService.SaveBotReplyAsync(conv.Id, replyText);

			// 6. Отправка фото/видео из Медиатеки (если выбрано Decision 2)
			if (selectedMediaToSend != null)
			{
				string tempLocalPath = string.Empty;
				try
				{
					if (!Directory.Exists(_siteSettings.TempFolder))
						Directory.CreateDirectory(_siteSettings.TempFolder);

					string ext = Path.GetExtension(selectedMediaToSend.FileName);
					if (string.IsNullOrWhiteSpace(ext))
						ext = selectedMediaToSend.MediaType == "video" ? ".mp4" : ".jpg";

					tempLocalPath = Path.Combine(_siteSettings.TempFolder, $"tg_gal_{Guid.NewGuid():N}{ext}");
					await _googleDriveUploader.DownloadFileAsync(selectedMediaToSend.GoogleDriveFileId, tempLocalPath);

					await Task.Delay(1200, context.CancellationToken);

					Message sentMediaMsg;
					using (var fs = File.OpenRead(tempLocalPath))
					{
						if (selectedMediaToSend.MediaType == "video")
						{
							var resInfo = await VideoService.GetVideoResolutionAsync(tempLocalPath);
							sentMediaMsg = await _botClient.SendVideo(
								chatId: msg.DirectChatId,
								video: InputFile.FromStream(fs, Path.GetFileName(tempLocalPath)),
								duration: resInfo?.DurationSeconds,
								width: resInfo?.Width,
								height: resInfo?.Height,
								supportsStreaming: true,
								directMessagesTopicId: msg.TopicId,
								cancellationToken: context.CancellationToken);
						}
						else
						{
							sentMediaMsg = await _botClient.SendPhoto(
								chatId: msg.DirectChatId,
								photo: InputFile.FromStream(fs, Path.GetFileName(tempLocalPath)),
								directMessagesTopicId: msg.TopicId,
								cancellationToken: context.CancellationToken);
						}
					}

					_db.TelegramChannelSentMedias.Add(new TelegramChannelSentMedia
					{
						ConversationId = conv.Id,
						MediaItemId = selectedMediaToSend.Id,
						SentAtUtc = DateTime.UtcNow
					});
					await _db.SaveChangesAsync(context.CancellationToken);

					await _redis.StringSetAsync(mediaCooldownKey, "1", TimeSpan.FromMinutes(20));

					string? sentTgFileId = selectedMediaToSend.MediaType == "video"
						? sentMediaMsg.Video?.FileId
						: sentMediaMsg.Photo?[^1].FileId;

					string? inboxMediaUrl = !string.IsNullOrEmpty(sentTgFileId) ? $"tg_file:{sentTgFileId}" : null;
					string inboxLabel = selectedMediaToSend.MediaType == "video" ? "🎬 Видеозапись" : "📷 Фотография";

					await _inboxService.SaveBotReplyAsync(conv.Id, inboxLabel, mediaUrl: inboxMediaUrl, mediaType: selectedMediaToSend.MediaType);

					if (shouldExtractPersonalFact)
					{
						await TryUpdateLongTermMemoryAsync(conv, chatHistory, unreadUserMsgsCount, msg.SenderName, context.CancellationToken);
					}

					_logger.LogInformation("🖼️ [TG Channel DM] Отправлено {Type} из «{Cat}» пользователю {User}.",
						selectedMediaToSend.MediaType, selectedMediaCategoryName, msg.SenderName);
				}
				catch (Exception mediaEx)
				{
					_logger.LogWarning(mediaEx, "⚠️ [TG Media Gallery] Ошибка отправки медиа #{Id} для {User}",
						selectedMediaToSend.Id, msg.SenderName);
				}
				finally
				{
					if (!string.IsNullOrEmpty(tempLocalPath) && File.Exists(tempLocalPath))
					{
						try { File.Delete(tempLocalPath); } catch { }
					}
				}
			}

			if (shouldExtractPersonalFact)
			{
				await TryUpdateLongTermMemoryAsync(conv, chatHistory, unreadUserMsgsCount, msg.SenderName, context.CancellationToken);
			}

			_logger.LogInformation("✅ [TG Channel DM] Ответ отправлен в Инбокс и пользователю {User} (канал '{Channel}', topic {TopicId}).",
				msg.SenderName, channel.ChannelTitle, msg.TopicId);
		}
		finally
		{
			await _redis.KeyDeleteAsync(busyKey);
		}
	}

	private async Task TrySendRandomReactionAsync(
		long chatId,
		int messageId,
		string? allowedReactions,
		string senderName,
		CancellationToken ct)
	{
		string emoji = PickRandomTelegramEmoji(allowedReactions);
		try
		{
			await _botClient.SetMessageReaction(
				chatId: chatId,
				messageId: messageId,
				reaction: new ReactionType[] { new ReactionTypeEmoji { Emoji = emoji } },
				isBig: false,
				cancellationToken: ct);

			_logger.LogInformation("❤️ [TG Channel DM] Поставлена реакция {Emoji} на #{MsgId} для {User}",
				emoji, messageId, senderName);
		}
		catch (ApiRequestException apiEx)
		{
			_logger.LogWarning("⚠️ [TG Channel DM] Не удалось поставить реакцию {Emoji} на #{MsgId} ({Code}): {Err}",
				emoji, messageId, apiEx.ErrorCode, apiEx.Message);
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "⚠️ [TG Channel DM] Ошибка при отправке реакции на #{MsgId}", messageId);
		}
	}

	private async Task TryUpdateLongTermMemoryAsync(
		Data.Entities.Inbox.InboxConversation conv,
		List<AiRequest> chatHistory,
		int unreadCount,
		string senderName,
		CancellationToken ct)
	{
		try
		{
			var latestUserMessages = chatHistory
				.Where(m => m.Role == "user")
				.TakeLast(Math.Max(1, Math.Min(unreadCount, 5)))
				.Select(m => m.Text)
				.ToList();

			if (latestUserMessages.Count == 0) return;

			string existingMemory = ExtractMemoryBody(conv.AiContext);
			string existingBlock = string.IsNullOrWhiteSpace(existingMemory) ? "None" : existingMemory;
			string latestBlock = string.Join("\n", latestUserMessages);

			string prompt =
				"You maintain a detailed long-term memory dossier about a Telegram user for an AI assistant.\n\n" +
				$"Existing memory facts:\n{existingBlock}\n\n" +
				$"Latest user message(s):\n{latestBlock}\n\n" +
				"Task:\n" +
				"Extract ANY personal facts AND small characterizing details about the user from the latest message(s) " +
				"(real name, age, city/country/travel, job/study, daily schedule, hobbies, gym/sports, pets, car, " +
				"things they like or dislike, favorite food/drinks/music/movies, style/appearance details, " +
				"personal tastes, what they find attractive, relationship status, plans, or quirks) " +
				"and merge them with existing facts.\n" +
				"Rules:\n" +
				"- Replace outdated/conflicting facts (e.g. if user moved to a new city, update it).\n" +
				"- Keep max 20 concise bullet points in Russian, each starting with \"- \".\n" +
				"- Capture even subtle preferences (e.g. '- Любит брюнеток', '- Пьёт кофе по утрам', '- Работает в ночную смену').\n" +
				"- Do NOT invent anything. Ignore empty greetings ('привет', 'how are you') or compliments purely about the assistant with zero info about the user.\n" +
				"- If there are NO new details to add or update, output EXACTLY: NO_CHANGES\n" +
				"- Otherwise output ONLY the updated bullet list starting with \"- \".";

			var extracted = await _aiService.GeminiRequestWithUsageAsync(prompt, null);
			if (extracted == null || string.IsNullOrWhiteSpace(extracted.Text)) return;

			string trimmed = extracted.Text.Trim();
			if (trimmed.Contains("NO_CHANGES", StringComparison.OrdinalIgnoreCase))
			{
				_logger.LogInformation("🧠 [TG Long Memory] Новых деталей для {User} не найдено (NO_CHANGES).", senderName);
				return;
			}

			var bulletLines = trimmed
				.Split('\n', StringSplitOptions.RemoveEmptyEntries)
				.Select(l => l.Trim())
				.Where(l => l.StartsWith("-") || l.StartsWith("•") || l.StartsWith("*"))
				.Select(l => "- " + l.TrimStart('-', '•', '*', ' '))
				.Distinct()
				.Take(20)
				.ToList();

			if (bulletLines.Count == 0) return;

			string mergedContext = $"{MemorySectionMarker}\n{string.Join("\n", bulletLines)}";

			await _db.InboxConversations
				.Where(c => c.Id == conv.Id)
				.ExecuteUpdateAsync(s => s.SetProperty(c => c.AiContext, mergedContext), ct);

			conv.AiContext = mergedContext;

			var contextRedisKey = $"tg_dm:user_context:{conv.BotId}:{conv.Id}";
			await _redis.StringSetAsync(contextRedisKey, mergedContext, TimeSpan.FromHours(24));

			_logger.LogInformation("🧠 [TG Long Memory] Обновлена долгая память {User} (фактов: {Count}).", senderName, bulletLines.Count);
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "⚠️ [TG Long Memory] Не удалось обновить долгую память для {User}", senderName);
		}
	}

	private static string ExtractMemoryBody(string? aiContext)
	{
		if (string.IsNullOrWhiteSpace(aiContext)) return string.Empty;
		int start = aiContext.IndexOf(MemorySectionMarker, StringComparison.OrdinalIgnoreCase);
		if (start < 0) return aiContext.Trim();
		return aiContext.Substring(start + MemorySectionMarker.Length).Trim();
	}

	private async Task<string> ResolveOrAnalyzeTelegramMediaAsync(
		Data.Entities.Inbox.InboxMessage m,
		Data.Entities.TelegramChannelSettings channel,
		CancellationToken ct)
	{
		string mediaType = m.MediaType ?? "image";
		var cacheKey = $"tg_dm:media_desc:{m.Id}";

		var cached = await _redis.StringGetAsync(cacheKey);
		if (cached.HasValue && !string.IsNullOrWhiteSpace(cached.ToString()))
			return cached.ToString();

		bool isAllowed = mediaType switch
		{
			"image" => channel.ProcessPhotos,
			"video" => channel.ProcessVideos,
			"audio" => channel.ProcessAudios,
			_ => false
		};

		if (!isAllowed)
			return $"[Пользователь отправил {mediaType}, но в настройках канала анализ этого типа файлов отключен]";

		string fileId = m.MediaUrl!.Substring("tg_file:".Length);
		string tempInputPath = string.Empty;
		string? processedVideoPath = null;

		try
		{
			var tgFile = await _botClient.GetFile(fileId, ct);
			if (string.IsNullOrEmpty(tgFile.FilePath))
				return $"[Не удалось получить файл {mediaType} из Telegram]";

			if (tgFile.FileSize > 40 * 1024 * 1024)
				return $"[Пользователь отправил {mediaType} больше 40 МБ]";

			string resultText;

			if (mediaType == "image")
			{
				using var ms = new MemoryStream();
				await _botClient.DownloadFile(tgFile.FilePath, ms, ct);
				string base64 = Convert.ToBase64String(ms.ToArray());

				var res = await _aiService.GeminiRequestWithImageWithUsageAsync(
					"Analyze what is depicted on this photo and give a concise description in 1-2 sentences. Response format: only the response text, no quotes or formatting.",
					base64);
				resultText = $"[Photo]: {res.Text}";
			}
			else if (mediaType == "audio")
			{
				using var ms = new MemoryStream();
				await _botClient.DownloadFile(tgFile.FilePath, ms, ct);
				string base64 = Convert.ToBase64String(ms.ToArray());

				var res = await _aiService.GeminiAudioToTextWithUsageAsync(base64);
				resultText = $"[voice message]: {res.Text}";
			}
			else if (mediaType == "video")
			{
				if (!Directory.Exists(_siteSettings.TempFolder))
					Directory.CreateDirectory(_siteSettings.TempFolder);

				tempInputPath = Path.Combine(_siteSettings.TempFolder, $"tg_ai_in_{Guid.NewGuid():N}.mp4");
				using (var fs = new FileStream(tempInputPath, FileMode.Create, FileAccess.Write, FileShare.None))
				{
					await _botClient.DownloadFile(tgFile.FilePath, fs, ct);
				}

				long rawSize = new FileInfo(tempInputPath).Length;
				string base64Video;
				if (rawSize <= 2_500_000)
				{
					base64Video = Convert.ToBase64String(await File.ReadAllBytesAsync(tempInputPath, ct));
				}
				else
				{
					processedVideoPath = await VideoService.TrimAndCompressVideoForAiAsync(tempInputPath, _logger);
					base64Video = Convert.ToBase64String(await File.ReadAllBytesAsync(processedVideoPath, ct));
				}

				var res = await _aiService.GeminiRequestWithVideoWithUsageAsync(
					"Analyze what happens in this short video sent by the user and summarize it in 1-2 concise sentences (key person/objects, action, mood). Response format: only the response text, no quotes or formatting.",
					base64Video);
				resultText = $"[Video]: {res.Text}";
			}
			else
			{
				resultText = $"[Медиа: {mediaType}]";
			}

			await _redis.StringSetAsync(cacheKey, resultText, TimeSpan.FromDays(7));
			return resultText;
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "⚠️ [TG Media AI] Ошибка распознавания {Type} для msg #{Id}", mediaType, m.Id);
			return $"[Пользователь отправил {mediaType}, но не удалось его распознать]";
		}
		finally
		{
			if (!string.IsNullOrEmpty(tempInputPath) && File.Exists(tempInputPath))
				try { File.Delete(tempInputPath); } catch { }
			if (!string.IsNullOrEmpty(processedVideoPath) && processedVideoPath != tempInputPath && File.Exists(processedVideoPath))
				try { File.Delete(processedVideoPath); } catch { }
		}
	}

	private static string PickRandomTelegramEmoji(string? allowedReactions)
	{
		if (string.IsNullOrWhiteSpace(allowedReactions))
			return "👍";

		var emojis = new List<string>();
		var enumerator = StringInfo.GetTextElementEnumerator(allowedReactions);
		while (enumerator.MoveNext())
		{
			string el = enumerator.GetTextElement().Replace("\uFE0F", "").Trim();
			if (!string.IsNullOrEmpty(el) && el != ",")
			{
				emojis.Add(el);
			}
		}

		if (emojis.Count == 0) return "👍";
		return emojis[Random.Shared.Next(emojis.Count)];
	}
}