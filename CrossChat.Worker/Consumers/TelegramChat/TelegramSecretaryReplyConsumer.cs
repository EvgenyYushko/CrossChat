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

public class TelegramSecretaryReplyDefinition : ConsumerDefinition<TelegramSecretaryReplyConsumer>
{
	public TelegramSecretaryReplyDefinition()
	{
		EndpointName = "telegram-secretary-reply-queue";
		ConcurrentMessageLimit = 4;
	}

	protected override void ConfigureConsumer(
		IReceiveEndpointConfigurator endpointConfigurator,
		IConsumerConfigurator<TelegramSecretaryReplyConsumer> consumerConfigurator)
	{
		endpointConfigurator.UseConcurrencyLimit(4);
		endpointConfigurator.UseMessageRetry(r => r.Interval(2, 1000));
	}
}

public class TelegramSecretaryReplyConsumer : IConsumer<TelegramSecretaryReplyCommand>
{
	private readonly ILogger<TelegramSecretaryReplyConsumer> _logger;
	private readonly AppDbContext _db;
	private readonly ITelegramBotClient _botClient;
	private readonly IAiService _aiService;
	private readonly IDatabase _redis;

	public TelegramSecretaryReplyConsumer(
		ILogger<TelegramSecretaryReplyConsumer> logger,
		AppDbContext db,
		ITelegramBotClient botClient,
		IAiService aiService,
		IConnectionMultiplexer redisMux)
	{
		_logger = logger;
		_db = db;
		_botClient = botClient;
		_aiService = aiService;
		_redis = redisMux.GetDatabase();
	}

	public async Task Consume(ConsumeContext<TelegramSecretaryReplyCommand> context)
	{
		var msg = context.Message;

		var targetTimeKey = $"debounce:target_time:tg_sec:{msg.SecretarySettingsId}:{msg.ChatId}";
		var activeTimerKey = $"debounce:timer_active:tg_sec:{msg.SecretarySettingsId}:{msg.ChatId}";

		var storedTicks = await _redis.StringGetAsync(targetTimeKey);
		if (storedTicks.HasValue && long.TryParse(storedTicks, out long ticks))
		{
			var remaining = new DateTime(ticks, DateTimeKind.Utc) - DateTime.UtcNow;
			if (remaining > TimeSpan.FromSeconds(1.5))
			{
				_logger.LogInformation("[TG Secretary] ⏳ {User} ещё пишет. Ждём {Sec:F0}с...", msg.SenderName, remaining.TotalSeconds);
				await context.SchedulePublish(remaining, msg);
				return;
			}
		}

		await _redis.KeyDeleteAsync(targetTimeKey);
		await _redis.KeyDeleteAsync(activeTimerKey);

		var humanPauseKey = $"tg_sec:human_pause:{msg.SecretarySettingsId}:{msg.ChatId}";
		if (await _redis.KeyExistsAsync(humanPauseKey))
		{
			_logger.LogInformation("[TG Secretary] 👤 Чат {ChatId} на ручной паузе (ответил владелец). ИИ молчит.", msg.ChatId);
			return;
		}

		var busyKey = $"lock:dialog_busy:tg_sec:{msg.SecretarySettingsId}:{msg.ChatId}";
		if (!await _redis.StringSetAsync(busyKey, "1", TimeSpan.FromSeconds(60), When.NotExists))
		{
			await context.SchedulePublish(TimeSpan.FromSeconds(5), msg);
			return;
		}

		try
		{
			var sec = await _db.TelegramSecretarySettings
				.AsNoTracking()
				.FirstOrDefaultAsync(s => s.Id == msg.SecretarySettingsId, context.CancellationToken);

			if (sec == null || !sec.IsActive || !sec.CanReply || string.IsNullOrEmpty(sec.BusinessConnectionId))
				return;

			var historyKey = $"tg_sec:history:{sec.Id}:{msg.ChatId}";
			var rawHistory = await _redis.ListRangeAsync(historyKey);
			var chatHistory = new List<AiRequest>();

			foreach (var item in rawHistory)
			{
				try
				{
					var parsed = JsonSerializer.Deserialize<AiRequest>(item.ToString());
					if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Text))
						chatHistory.Add(parsed);
				}
				catch { }
			}

			if (chatHistory.Count == 0 || chatHistory[^1].Role != "user")
				return;

			// Показываем статус «печатает...» от лица профиля!
			try
			{
				await _botClient.SendChatAction(
					chatId: msg.ChatId,
					action: ChatAction.Typing,
					businessConnectionId: sec.BusinessConnectionId,
					cancellationToken: context.CancellationToken);
			}
			catch { }

			string systemPrompt = !string.IsNullOrWhiteSpace(sec.SystemPrompt)
				? sec.SystemPrompt
				: "Ты общаешься в личных сообщениях Telegram от своего лица. Отвечай живо, кратко и естественно.";

			systemPrompt += $"\n\nINTERLOCUTOR NAME: {msg.SenderName}.";

			var aiResult = await _aiService.GetAnswerWithUsageAsync(systemPrompt, chatHistory, null);
			string replyText = (aiResult?.Text ?? string.Empty).Trim();

			if (string.IsNullOrWhiteSpace(replyText)) return;
			if (replyText.Length > 4000) replyText = replyText.Substring(0, 4000);

			// Небольшая человеческая пауза
			await Task.Delay(Random.Shared.Next(1500, 3500), context.CancellationToken);

			// Отправка от лица подключённого Telegram-аккаунта!
			await _botClient.SendMessage(
				chatId: msg.ChatId,
				text: replyText,
				parseMode: ParseMode.None,
				businessConnectionId: sec.BusinessConnectionId,
				cancellationToken: context.CancellationToken);

			await _redis.ListRightPushAsync(historyKey, JsonSerializer.Serialize(new AiRequest
			{
				Role = "model",
				Text = replyText
			}));
			await _redis.ListTrimAsync(historyKey, -16, -1);
			await _redis.KeyExpireAsync(historyKey, TimeSpan.FromDays(7));

			_logger.LogInformation("✅ [TG Secretary] Ответ отправлен {User} от лица @{Account}.", msg.SenderName, sec.Username ?? sec.TelegramUserId.ToString());
		}
		finally
		{
			await _redis.KeyDeleteAsync(busyKey);
		}
	}
}