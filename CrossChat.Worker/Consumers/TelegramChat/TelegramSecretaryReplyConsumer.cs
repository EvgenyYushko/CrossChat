using System.Globalization;
using System.Text.RegularExpressions;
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
using static CrossChat.Integrations.Helpers.TimeZoneHelper;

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
	private readonly IInboxService _inboxService;
	private readonly IAiService _aiService;
	private readonly IDatabase _redis;

	public TelegramSecretaryReplyConsumer(
		ILogger<TelegramSecretaryReplyConsumer> logger,
		AppDbContext db,
		ITelegramBotClient botClient,
		IInboxService inboxService,
		IAiService aiService,
		IConnectionMultiplexer redisMux)
	{
		_logger = logger;
		_db = db;
		_botClient = botClient;
		_inboxService = inboxService;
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

		var busyKey = $"lock:dialog_busy:tg_sec:{msg.SecretarySettingsId}:{msg.ChatId}";
		if (!await _redis.StringSetAsync(busyKey, "1", TimeSpan.FromSeconds(90), When.NotExists))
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

			var conv = await _db.InboxConversations
				.AsNoTracking()
				.FirstOrDefaultAsync(c => c.Id == msg.ConversationId, context.CancellationToken);

			if (conv == null) return;

			// 1. Проверка Human Takeover из Единого Инбокса
			if (conv.IsHumanTakeover)
			{
				if (conv.HumanTakeoverUntil.HasValue && conv.HumanTakeoverUntil.Value > DateTime.UtcNow)
				{
					_logger.LogInformation("[TG Secretary] 👤 Диалог #{ConvId} перехвачен менеджером до {Until:HH:mm} UTC. Бот молчит.",
						conv.Id, conv.HumanTakeoverUntil.Value);
					return;
				}
				else if (!conv.HumanTakeoverUntil.HasValue)
				{
					_logger.LogInformation("[TG Secretary] 👤 Диалог #{ConvId} в ручном режиме. Бот молчит.", conv.Id);
					return;
				}
				else
				{
					await _inboxService.ToggleHumanTakeoverAsync(conv.Id, false);
				}
			}

			// 2. Загружаем контекст переписки из БД Инбокса (последние 20 сообщений)
			var recentMessages = await _db.InboxMessages
				.AsNoTracking()
				.Where(m => m.ConversationId == conv.Id)
				.OrderByDescending(m => m.CreatedAtUtc)
				.Take(20)
				.ToListAsync(context.CancellationToken);

			recentMessages.Reverse();

			if (recentMessages.Count == 0 || !recentMessages[^1].IsIncoming)
				return;

			// 3. Помечаем последнее сообщение ПРОЧИТАННЫМ (две галочки), затем ждём 1–1.5 сек и включаем «печатает...»
			int latestIncomingMsgId = msg.TriggerMessageId;
			var lastExtId = recentMessages[^1].ExternalMessageId;
			if (!string.IsNullOrEmpty(lastExtId))
			{
				var lastPart = lastExtId.Split(':').LastOrDefault();
				if (int.TryParse(lastPart, out int parsedId))
					latestIncomingMsgId = parsedId;
			}

			try
			{
				await _botClient.ReadBusinessMessage(
					businessConnectionId: sec.BusinessConnectionId,
					chatId: msg.ChatId,
					messageId: latestIncomingMsgId,
					cancellationToken: context.CancellationToken);
			}
			catch { }

			await Task.Delay(Random.Shared.Next(1000, 1800), context.CancellationToken);

			try
			{
				await _botClient.SendChatAction(
					chatId: msg.ChatId,
					action: ChatAction.Typing,
					businessConnectionId: sec.BusinessConnectionId,
					cancellationToken: context.CancellationToken);
			}
			catch { }

			var chatHistory = recentMessages.Select(m => new AiRequest
			{
				Role = m.IsIncoming ? "user" : "model",
				Text = m.Text
			}).ToList();

			string systemPrompt = !string.IsNullOrWhiteSpace(sec.SystemPrompt)
				? sec.SystemPrompt
				: "Ты общаешься в личных сообщениях Telegram от своего лица. Отвечай живо, кратко и естественно на языке собеседника.";

			var localNow = DateTimeNow;
			systemPrompt += $"\n\nINTERLOCUTOR NAME: {msg.SenderName}.";
			systemPrompt += $"\nCURRENT LOCAL TIME: {localNow.ToString("dddd, MMM d, yyyy, HH:mm", CultureInfo.InvariantCulture)}.";

			var aiResult = await _aiService.GetAnswerWithUsageAsync(systemPrompt, chatHistory, null);
			string replyText = (aiResult?.Text ?? string.Empty).Trim();

			if (string.IsNullOrWhiteSpace(replyText))
			{
				_logger.LogWarning("⚠️ [TG Secretary] ИИ вернул пустой ответ для {User}.", msg.SenderName);
				return;
			}

			// 4. Отправляем по кусочкам с заметным «печатает...» и сохранением в Инбокс
			await SendHumanChunksAsync(
				msg.ChatId,
				sec.BusinessConnectionId,
				replyText,
				conv.Id,
				context.CancellationToken);

			_logger.LogInformation("✅ [TG Secretary] Ответ отправлен в Инбокс и {User} от лица @{Account}.",
				msg.SenderName, sec.Username ?? sec.TelegramUserId.ToString());
		}
		finally
		{
			await _redis.KeyDeleteAsync(busyKey);
		}
	}

	private async Task SendHumanChunksAsync(
		long chatId,
		string businessConnectionId,
		string fullText,
		int conversationId,
		CancellationToken ct)
	{
		var chunks = SplitIntoHumanChunks(fullText, 120);

		for (int i = 0; i < chunks.Count; i++)
		{
			string chunk = chunks[i];
			if (chunk.Length > 4000) chunk = chunk.Substring(0, 4000);

			int typingMs = Math.Clamp(chunk.Length * 90, 2500, 6000);

			// В Telegram статус «печатает...» держится до 5 секунд — обновляем при необходимости
			try
			{
				await _botClient.SendChatAction(
					chatId: chatId,
					action: ChatAction.Typing,
					businessConnectionId: businessConnectionId,
					cancellationToken: ct);
			}
			catch { }

			if (typingMs > 4200)
			{
				await Task.Delay(4000, ct);
				try
				{
					await _botClient.SendChatAction(
						chatId: chatId,
						action: ChatAction.Typing,
						businessConnectionId: businessConnectionId,
						cancellationToken: ct);
				}
				catch { }
				await Task.Delay(typingMs - 4000, ct);
			}
			else
			{
				await Task.Delay(typingMs, ct);
			}

			await _botClient.SendMessage(
				chatId: chatId,
				text: chunk,
				parseMode: ParseMode.None,
				businessConnectionId: businessConnectionId,
				cancellationToken: ct);

			await _inboxService.SaveBotReplyAsync(conversationId, chunk);

			if (i < chunks.Count - 1)
			{
				await Task.Delay(Random.Shared.Next(900, 1800), ct);
			}
		}
	}

	private static List<string> SplitIntoHumanChunks(string text, int maxChunkLength)
	{
		var chunks = new List<string>();
		if (string.IsNullOrWhiteSpace(text)) return chunks;

		var paragraphs = text.Split(new[] { "\n" }, StringSplitOptions.RemoveEmptyEntries);

		foreach (var paragraph in paragraphs)
		{
			if (paragraph.Length <= maxChunkLength)
			{
				chunks.Add(paragraph.Trim());
				continue;
			}

			var sentences = Regex.Split(paragraph, @"(?<=[.!?])\s+");
			var currentChunk = "";

			foreach (var sentence in sentences)
			{
				if (currentChunk.Length + sentence.Length <= maxChunkLength)
				{
					currentChunk += (currentChunk.Length > 0 ? " " : "") + sentence;
				}
				else
				{
					if (!string.IsNullOrEmpty(currentChunk)) chunks.Add(currentChunk.Trim());
					currentChunk = sentence;
				}
			}

			if (!string.IsNullOrEmpty(currentChunk)) chunks.Add(currentChunk.Trim());
		}

		return chunks;
	}
}