using System.Globalization;
using System.Net;
using System.Text;
using CrossChat.Data;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Models;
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
	private readonly IDatabase _redis;

	public TelegramChannelDmReplyConsumer(
		ILogger<TelegramChannelDmReplyConsumer> logger,
		AppDbContext db,
		ITelegramBotClient botClient,
		ITelegramService telegramService,
		IInboxService inboxService,
		IGeminiDecisionService decisionService,
		IAiService aiService,
		IConnectionMultiplexer redisMux)
	{
		_logger = logger;
		_db = db;
		_botClient = botClient;
		_telegramService = telegramService;
		_inboxService = inboxService;
		_decisionService = decisionService;
		_aiService = aiService;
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
		if (!await _redis.StringSetAsync(busyKey, "1", TimeSpan.FromSeconds(60), When.NotExists))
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

			var chatHistory = recentMessages.Select(m => new AiRequest
			{
				Role = m.IsIncoming ? "user" : "model",
				Text = m.Text
			}).ToList();

			int targetMessageId = msg.TriggerMessageId;
			var lastExtId = recentMessages[^1].ExternalMessageId;
			if (!string.IsNullOrEmpty(lastExtId))
			{
				var lastPart = lastExtId.Split(':').LastOrDefault();
				if (int.TryParse(lastPart, out int parsedMsgId))
					targetMessageId = parsedMsgId;
			}

			// 3. Оценка через Gemini Decision 2 -> 1
			var transcript = new StringBuilder();
			foreach (var h in chatHistory)
			{
				transcript.AppendLine($"{(h.Role == "model" ? "[Assistant]" : "[User]")}: {h.Text}");
			}

			var decision = await _decisionService.EvaluateDirectReplyAsync(transcript.ToString(), context.CancellationToken);
			if (decision.IsSuccess)
			{
				_logger.LogInformation("🧠 [{Model}] TG Channel '{Channel}' | {User}: Ответ={R:P0} | Спам={S:P0} | Человек={H:P0} | {Ms}мс",
					decision.ModelName ?? "Decision", channel.ChannelTitle, msg.SenderName,
					decision.NeedsReplyProb, decision.IsSpamProb, decision.NeedsHumanProb, decision.ElapsedMs);

				if (decision.IsSpamProb >= 0.85)
				{
					_logger.LogInformation("🚫 [TG Channel DM] Спам от {User} в канале '{Channel}' — игнорируем.", msg.SenderName, channel.ChannelTitle);
					return;
				}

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

				if (decision.NeedsReplyProb < 0.45 && !isLastMessageForToday)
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

			// 4. Выбор этапного промпта СТРОГО по количеству НАШИХ ответов (бот + менеджер)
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
			systemPrompt += $"\nCURRENT LOCAL TIME: {localNow.ToString("dddd, MMM d, yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture)}.";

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

			if (replyText.Length > 4000)
			{
				replyText = replyText.Substring(0, 4000);
			}

			if (channel.AutoReactToMessages && Random.Shared.Next(100) < 50)
			{
				await TrySendRandomReactionAsync(
					msg.DirectChatId,
					targetMessageId,
					channel.AllowedReactions,
					msg.SenderName,
					context.CancellationToken);
			}

			// 5. Отправляем ответ строго в топик пользователя от имени канала
			await _botClient.SendMessage(
				chatId: msg.DirectChatId,
				text: replyText,
				parseMode: ParseMode.None,
				directMessagesTopicId: msg.TopicId,
				cancellationToken: context.CancellationToken);

			// 6. Сохраняем ответ бота в Инбокс БД и пушим в SignalR
			await _inboxService.SaveBotReplyAsync(conv.Id, replyText);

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