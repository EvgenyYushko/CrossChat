using System.Net;
using System.Text;
using System.Text.Json;
using CrossChat.Data;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Models;
using CrossChat.Worker.Contracts;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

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
	private readonly IGeminiDecisionService _decisionService;
	private readonly IAiService _aiService;
	private readonly IDatabase _redis;

	public TelegramChannelDmReplyConsumer(
		ILogger<TelegramChannelDmReplyConsumer> logger,
		AppDbContext db,
		ITelegramBotClient botClient,
		ITelegramService telegramService,
		IGeminiDecisionService decisionService,
		IAiService aiService,
		IConnectionMultiplexer redisMux)
	{
		_logger = logger;
		_db = db;
		_botClient = botClient;
		_telegramService = telegramService;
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
				_logger.LogInformation("[TG Channel DM] ⏳ Пользователь {User} еще пишет в топик {TopicId}. Ждём {Sec:F0}с...",
					msg.SenderName, msg.TopicId, remaining.TotalSeconds);
				await context.SchedulePublish(remaining, msg);
				return;
			}
		}

		await _redis.KeyDeleteAsync(targetTimeKey);
		await _redis.KeyDeleteAsync(activeTimerKey);

		var humanPauseKey = $"tg_dm:human_pause:{msg.ChannelSettingsId}:{msg.TopicId}";
		if (await _redis.KeyExistsAsync(humanPauseKey))
		{
			_logger.LogInformation("[TG Channel DM] 👤 Топик {TopicId} на ручной паузе (ответил владелец). ИИ молчит.", msg.TopicId);
			return;
		}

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
			{
				return;
			}

			var historyKey = $"tg_dm:history:{channel.Id}:{msg.TopicId}";
			var rawHistory = await _redis.ListRangeAsync(historyKey);
			var chatHistory = new List<AiRequest>();

			foreach (var item in rawHistory)
			{
				try
				{
					var parsed = JsonSerializer.Deserialize<AiRequest>(item.ToString());
					if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Text))
					{
						chatHistory.Add(parsed);
					}
				}
				catch { }
			}

			if (chatHistory.Count == 0 || chatHistory[^1].Role != "user")
			{
				return;
			}

			// 1. Оценка через Gemini Decision 2 -> 1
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
					await _redis.StringSetAsync(humanPauseKey, "1", TimeSpan.FromHours(2));

					string lastText = chatHistory.LastOrDefault(m => m.Role == "user")?.Text ?? "[Сообщение]";
					string notifyText =
						$"🙋 <b>НУЖЕН ОТВЕТ ВЛАДЕЛЬЦА В КАНАЛЕ!</b>\n\n" +
						$"<b>Канал:</b> «{WebUtility.HtmlEncode(channel.ChannelTitle)}»\n" +
						$"<b>От кого:</b> {WebUtility.HtmlEncode(msg.SenderName)}\n" +
						$"<b>Сообщение:</b> «{WebUtility.HtmlEncode(lastText)}»\n\n" +
						$"⏸ <i>ИИ поставлен на паузу в этом диалоге на 2 часа. Ответьте пользователю напрямую в Telegram.</i>";

					try { await _telegramService.SendMessageToAdmin(notifyText); } catch { }
					return;
				}

				if (decision.NeedsReplyProb < 0.45)
				{
					_logger.LogInformation("💬 [TG Channel DM] Ответ не требуется ({Prob:P0}).", decision.NeedsReplyProb);
					return;
				}
			}

			// 2. Генерация ответа ИИ
			string systemPrompt = !string.IsNullOrWhiteSpace(channel.DirectMessagesPrompt)
				? channel.DirectMessagesPrompt
				: "Ты ассистент Telegram-канала. Отвечай живо, дружелюбно и кратко на языке собеседника.";

			systemPrompt += $"\n\nINTERLOCUTOR NAME: {msg.SenderName}.";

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

			// 3. Отправка ответа строго в топик пользователя от имени канала
			await _botClient.SendMessage(
				chatId: msg.DirectChatId,
				text: replyText,
				parseMode: ParseMode.None,
				directMessagesTopicId: msg.TopicId,
				cancellationToken: context.CancellationToken);

			// 4. Записываем ответ бота в историю Redis
			await _redis.ListRightPushAsync(historyKey, JsonSerializer.Serialize(new AiRequest
			{
				Role = "model",
				Text = replyText
			}));
			await _redis.ListTrimAsync(historyKey, -16, -1);
			await _redis.KeyExpireAsync(historyKey, TimeSpan.FromDays(7));

			_logger.LogInformation("✅ [TG Channel DM] Ответ отправлен пользователю {User} в канале '{Channel}' (topic {TopicId}).",
				msg.SenderName, channel.ChannelTitle, msg.TopicId);
		}
		finally
		{
			await _redis.KeyDeleteAsync(busyKey);
		}
	}
}