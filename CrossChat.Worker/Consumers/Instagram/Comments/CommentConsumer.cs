using CrossChat.Data;
using CrossChat.Data.Entities;
using CrossChat.Integrations.Helpers;
using CrossChat.Integrations.Interfaces;
using CrossChat.Worker.Contracts;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace CrossChat.Worker.Consumers.Instagram.Comments
{
	public class CommentConsumer : IConsumer<InstagramCommentReceived>
	{
		private readonly ILogger<CommentConsumer> _logger;
		private readonly AppDbContext _db;
		private readonly IInstagramService _instaService;
		private readonly IAiService _aiService;
		private readonly IInstagramConsole _console;
		private readonly IGeminiDecisionService _decisionService;
		private readonly IDatabase _redis;

		public CommentConsumer(
			ILogger<CommentConsumer> logger,
			AppDbContext db,
			IInstagramService instaService,
			IAiService aiService,
			IConnectionMultiplexer redis,
			IInstagramConsole console,
			IGeminiDecisionService decisionService)
		{
			_logger = logger;
			_db = db;
			_instaService = instaService;
			_aiService = aiService;
			_console = console;
			_decisionService = decisionService;
			_redis = redis.GetDatabase();
		}

		public async Task Consume(ConsumeContext<InstagramCommentReceived> context)
		{
			var msg = context.Message;

			// 1. ЗАЩИТА ОТ ДУБЛЕЙ ВЕБХУКА: не обрабатывать один коммент дважды (24 часа)
			var lockKey = $"lock:ig_comment:{msg.CommentId}";
			if (!await _redis.StringSetAsync(lockKey, "processing", TimeSpan.FromHours(24), When.NotExists))
			{
				_logger.LogInformation("[Comment] Комментарий {CommentId} уже обработан. Пропускаем дубль.", msg.CommentId);
				return;
			}

			try
			{
				// 2. Ищем настройки аккаунта
				var settings = await _db.InstagramSettings
					.AsNoTracking()
					.FirstOrDefaultAsync(s => s.InstagramBusinessId == msg.BusinessAccountId);

				if (settings == null || !settings.IsActive || string.IsNullOrEmpty(settings.AccessToken) || !settings.IsCommentsEnabled)
				{
					_logger.LogInformation("[Comment] Игнорируем коммент. Бот выключен или не настроен.");
					return;
				}

				// 2Б. ЕДИНЫЙ ИГНОР-ЛИСТ (из AI Диалогов)
				if (!string.IsNullOrEmpty(msg.Username))
				{
					string normUser = InstagramWhitelistHelper.NormalizeToken(msg.Username);
					bool isIgnoredUser = await _db.InstagramBotCustomers
						.AsNoTracking()
						.AnyAsync(c => c.InstagramSettingsId == settings.Id &&
									   c.IsIgnored &&
									   c.Username != null &&
									   c.Username.ToLower() == normUser);

					if (isIgnoredUser)
					{
						await _console.LogInfo($"🚫 [Comment] @{msg.Username} в игнор-листе — коммент пропущен.", settings.UserId, settings.Id);
						return;
					}
				}

				// 3. ПРОВЕРКА ПРАВИЛА: НЕ БОЛЕЕ 1 ОТВЕТА ОДНОМУ ПОЛЬЗОВАТЕЛЮ ПОД ОДНИМ ПОСТОМ (24 часа)
				// (Только проверяем! Запишем ключ только после фактической отправки ответа)
				string? userPostKey = !string.IsNullOrEmpty(msg.MediaId)
					? $"lock:ig_comment_user:{msg.MediaId}:{msg.Username}"
					: null;

				if (userPostKey != null && await _redis.KeyExistsAsync(userPostKey))
				{
					_logger.LogInformation("[Comment] Мы уже отвечали пользователю @{User} под постом {MediaId}. Пропускаем.", msg.Username, msg.MediaId);
					return;
				}

				int replyMode = settings.CommentReplyMode > 0 ? settings.CommentReplyMode : 2;
				string? replyText = null;

				await _console.Log($"Обработка комментария от @{msg.Username}: '{msg.Text}' (Режим: {replyMode})", settings.UserId, settings.Id);

				bool isAllowedForAi = settings.BotFilterMode != 1 ||
					InstagramWhitelistHelper.IsInWhitelist(settings.BotWhitelist, msg.Username);

				// === 1. ТОЛЬКО ШАБЛОНЫ (работают для ВСЕХ, даже в Тест-режиме ЛС) ===
				if (replyMode == 2)
				{
					replyText = await PickTemplateByLanguageAsync(settings, msg, context.CancellationToken);
				}
				// === 2. ТОЛЬКО ИИ (в Тест-режиме — только для белого списка) ===
				else if (replyMode == 1)
				{
					if (!isAllowedForAi)
					{
						_logger.LogInformation("[Comment] 🧪 Test Mode: ИИ-ответ для @{User} пропущен (нет в белом списке).", msg.Username);
						return;
					}

					replyText = await GenerateAiCommentReply(settings, msg);
				}
				// === 3. КОМБИНИРОВАННЫЙ (в Тест-режиме чужим ответит шаблоном вместо ИИ) ===
				else if (replyMode == 3)
				{
					if (isAllowedForAi)
					{
						try
						{
							replyText = await GenerateAiCommentReply(settings, msg);
						}
						catch (Exception aiEx)
						{
							_logger.LogWarning(aiEx, "[Comment] Сбой генерации ИИ для коммента {CommentId}. Переход на резервный шаблон.", msg.CommentId);
						}
					}
					else
					{
						_logger.LogInformation("[Comment] 🧪 Test Mode: для @{User} пропускаем ИИ и берём шаблон.", msg.Username);
					}

					if (string.IsNullOrWhiteSpace(replyText))
					{
						replyText = await PickTemplateByLanguageAsync(settings, msg, context.CancellationToken);
					}
				}

				if (string.IsNullOrWhiteSpace(replyText))
				{
					_logger.LogWarning("[Comment] Не удалось сформировать текст ответа для {CommentId}", msg.CommentId);
					return;
				}

				// =========================================================================
				// 4. ОЧЕЛОВЕЧИВАНИЕ: ПАУЗА 20-35 СЕКУНД (ИМИТАЦИЯ ЧТЕНИЯ И НАБОРА)
				// =========================================================================
				int humanPauseSeconds = Random.Shared.Next(20, 36);
				_logger.LogInformation("[Comment] ⏳ Пауза {Sec}с перед отправкой ответа для @{User}...", humanPauseSeconds, msg.Username);
				await Task.Delay(TimeSpan.FromSeconds(humanPauseSeconds), context.CancellationToken);

				// 5. Отправляем ответ в Инстаграм
				var replyId = await _instaService.ReplyToCommentAsync(msg.CommentId, replyText, settings.AccessToken);
				if (string.IsNullOrEmpty(replyId))
				{
					await _console.LogWarning($"⚠️ Не удалось отправить ответ на комментарий @{msg.Username} ({msg.CommentId}).", settings.UserId, settings.Id);
					return;
				}

				// Фиксируем 24ч лимит на пользователя под постом ТОЛЬКО после реальной отправки
				if (userPostKey != null)
				{
					await _redis.StringSetAsync(userPostKey, "answered", TimeSpan.FromHours(24));
				}

				await _console.Log($"✅ Ответили на комментарий @{msg.Username}: «{replyText}»", settings.UserId, settings.Id);
			}
			catch (Exception ex)
			{
				// Снимаем лок, чтобы Retry / DelayedRedelivery MassTransit реально сработали!
				await _redis.KeyDeleteAsync(lockKey);
				_logger.LogError(ex, "[Comment] Ошибка при ответе на коммент {CommentId}", msg.CommentId);
				throw;
			}
		}

		private async Task<string?> GenerateAiCommentReply(InstagramSettings settings, InstagramCommentReceived msg)
		{
			var fullPrompt = settings.CommentPrompt ?? "";
			fullPrompt += $"\nYou are replying to a PUBLIC COMMENT on Instagram. User @{msg.Username} wrote: '{msg.Text}'. Reply naturally and concisely in your persona.";

			return await _aiService.GeminiRequest(fullPrompt, null);
		}

		private async Task<string?> PickTemplateByLanguageAsync(
			InstagramSettings settings,
			InstagramCommentReceived msg,
			CancellationToken ct)
		{
			var langDecision = await _decisionService.EvaluateCommentLanguageAsync(msg.Text ?? "", ct);
			bool useRussian = langDecision.IsRussian;

			string langLabel = useRussian ? "RU" : "EN";
			_logger.LogInformation("[Comment Lang] @{User} «{Text}» -> {Lang} (RU prob: {Prob:P0}, {Ms} мс)",
				msg.Username, msg.Text, langLabel, langDecision.IsRussianProb, langDecision.ElapsedMs);

			await _console.LogInfo($"🌐 [Коммент] @{msg.Username}: выбран шаблон {langLabel} ({langDecision.IsRussianProb:P0} RU, {langDecision.ElapsedMs} мс)",
				settings.UserId, settings.Id);

			// Выбираем нужный список, с безопасным фоллбэком если один из списков не заполнен
			string? selectedPool = useRussian
				? (!string.IsNullOrWhiteSpace(settings.CommentTemplates) ? settings.CommentTemplates : settings.CommentTemplatesEn)
				: (!string.IsNullOrWhiteSpace(settings.CommentTemplatesEn) ? settings.CommentTemplatesEn : settings.CommentTemplates);

			return InstagramCommentEngine.GetRandomTemplate(selectedPool);
		}
	}
}