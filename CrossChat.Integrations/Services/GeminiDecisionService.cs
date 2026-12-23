using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using CrossChat.Integrations.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CrossChat.Integrations.Services
{
	public class GeminiDecisionService : IGeminiDecisionService
	{
		private readonly HttpClient _httpClient;
		private readonly ILogger<GeminiDecisionService> _logger;
		private readonly string _apiKey;

		private const string PrimaryModel = "gemini-decision-2";
		private const string FallbackModel = "gemini-decision-1";

		private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(6);
		private static long _v2CooldownUntilUtcTicks = 0;

		public GeminiDecisionService(
			HttpClient httpClient,
			IConfiguration config,
			ILogger<GeminiDecisionService> logger)
		{
			_httpClient = httpClient;
			_logger = logger;
			_apiKey = config["GEMINI_API_KEY"] ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? "";
		}

		public async Task<DirectReplyDecisionResult> EvaluateDirectReplyAsync(
			string conversationTranscript,
			CancellationToken ct = default,
			IReadOnlyList<MediaCategoryPromptOption>? mediaCategories = null)
		{
			var result = new DirectReplyDecisionResult();

			if (string.IsNullOrWhiteSpace(_apiKey) || string.IsNullOrWhiteSpace(conversationTranscript))
			{
				result.ErrorMessage = "Missing API key or empty transcript";
				return result;
			}

			var questions = new Dictionary<string, object>
			{
				["needs_reply"] = new
				{
					type = "noul",
					instructions = "Analyze the latest [User] message in the context of the Instagram Direct conversation. " +
						   "Does it require a meaningful text reply? " +
						   "Answer TRUE if the user asks a question, greets, flirts, shares news, makes a request, or invites further conversation. " +
						   "Answer FALSE if the latest message is ONLY emojis, stickers, laughter (like 'haha', 'лол', 'ахах'), " +
						   "or a brief closing acknowledgment that ends the turn (like 'ok', 'thanks', 'got it', 'ок', 'спасибо', 'понятно', 'хорошо', 'угу')."
				},
				["is_spam"] = new
				{
					type = "noul",
					instructions = "Is the latest [User] message unsolicited commercial spam, crypto/betting/promotion advertising, " +
						   "suspicious phishing links, mass-follow bot spam, or an automated promotional broadcast?"
				},
				["wants_link"] = new
				{
					type = "noul",
					instructions = "Is the latest [User] message asking for a link, URL, Telegram channel/group/username, " +
						   "external website, private page, or asking where to find/buy/subscribe to content " +
						   "(e.g. 'drop the link', 'send your tg', 'дай ссылку', 'скинь тг', 'где тебя найти')?"
				},
				["needs_human"] = new
				{
					type = "noul",
					instructions = "Should this conversation be handed over to a real human owner/manager right now? " +
						   "Answer TRUE if the user explicitly asks for a human/manager/admin, expresses anger or a complaint, " +
						   "reports a payment or order problem, or makes a specific business/collaboration inquiry."
				},
				["should_reply_with_voice"] = new
				{
					type = "noul",
					instructions = "Should the assistant reply with a rare voice note instead of plain text? " +
						   "Answer TRUE ONLY if: (1) the user sent a voice message, OR (2) the user explicitly asks for a voice/audio reply, " +
						   "OR (3) it is a truly special emotional moment where a voice note adds major value — AND the assistant has NOT already sent a voice message ('🎙️') in the recent messages. " +
						   "Answer FALSE for normal flirting, casual chat, factual questions, links, or frequent back-to-back voice notes."
				},
				["contains_personal_fact"] = new
				{
					type = "noul",
					instructions = "Did the latest [User] message(s) reveal ANY personal detail, preference, habit, or life context about the user themselves " +
								   "(such as their name, age, city/country/travel, job/study, daily schedule, hobbies, gym/sports, pets, car, " +
								   "what they like or dislike, favorite food/drinks/music/movies, personality quirks, what turns them on / what they find attractive, relationship status, or plans)? " +
								   "Answer TRUE even for small casual details mentioned inside small talk or alongside flirting. " +
								   "Answer FALSE ONLY if the message is purely about the assistant, a bare greeting ('hi', 'привет'), emojis, or a generic compliment with zero info about the user."
				}
			};

			if (mediaCategories != null && mediaCategories.Count > 0)
			{
				questions["wants_media"] = new
				{
					type = "noul",
					instructions = "Should the assistant attach a personal photo or short video right now? " +
								   "Answer TRUE if the user explicitly asks for a photo/video/pic/selfie ('скинь фото', 'покажись', 'send a pic'), " +
								   "OR if the conversation naturally and strongly calls for sharing a visual moment right now — " +
								   "AND the assistant has NOT just sent a photo/video ('📷' or '🎬') in the very last few turns. " +
								   "Answer FALSE for casual greetings, factual questions, spam, or plain acknowledgments."
				};

				foreach (var cat in mediaCategories)
				{
					string descHint = string.IsNullOrWhiteSpace(cat.Description) ? "" : $" ({cat.Description})";
					questions[$"media_cat_{cat.Id}"] = new
					{
						type = "noul",
						instructions = $"If sending a photo/video right now, does the user's request or conversation specifically match the category '{cat.Name}'{descHint}?"
					};
				}
			}

			var call = await SendDecisionWithFallbackAsync(conversationTranscript, questions, ct);
			result.ElapsedMs = call.ElapsedMs;
			result.ModelName = call.UsedModel;

			if (call.Response?.Answers == null)
			{
				result.ErrorMessage = call.ErrorMessage;
				return result;
			}

			var answers = call.Response.Answers;

			if (answers.TryGetValue("needs_reply", out var nr))
			{
				result.NeedsReplyProb = nr.Noul ?? 1.0;
				result.NeedsReplyConfidence = nr.Confidence ?? 1.0;
			}

			if (answers.TryGetValue("is_spam", out var sp))
			{
				result.IsSpamProb = sp.Noul ?? 0.0;
				result.IsSpamConfidence = sp.Confidence ?? 1.0;
			}

			if (answers.TryGetValue("wants_link", out var wl))
			{
				result.WantsLinkProb = wl.Noul ?? 0.0;
				result.WantsLinkConfidence = wl.Confidence ?? 1.0;
			}

			if (answers.TryGetValue("needs_human", out var nh))
			{
				result.NeedsHumanProb = nh.Noul ?? 0.0;
				result.NeedsHumanConfidence = nh.Confidence ?? 1.0;
			}

			if (answers.TryGetValue("should_reply_with_voice", out var sv))
			{
				result.ShouldVoiceReplyProb = sv.Noul ?? 0.0;
				result.ShouldVoiceReplyConfidence = sv.Confidence ?? 1.0;
			}

			if (answers.TryGetValue("contains_personal_fact", out var pf))
			{
				result.ContainsPersonalFactProb = pf.Noul ?? 0.0;
				result.ContainsPersonalFactConfidence = pf.Confidence ?? 1.0;
			}

			if (answers.TryGetValue("wants_media", out var wm))
			{
				result.WantsMediaProb = wm.Noul ?? 0.0;
				result.WantsMediaConfidence = wm.Confidence ?? 1.0;
			}

			if (mediaCategories != null)
			{
				foreach (var cat in mediaCategories)
				{
					if (answers.TryGetValue($"media_cat_{cat.Id}", out var catAns) && catAns.Noul.HasValue)
					{
						result.MediaCategoryProbs[cat.Id] = catAns.Noul.Value;
					}
				}
			}

			result.InputTokens = call.Response.Usage?.TotalInputTokens ?? 0;
			result.IsSuccess = true;
			return result;
		}

		public async Task<CommentLanguageDecisionResult> EvaluateCommentLanguageAsync(string commentText, CancellationToken ct = default)
		{
			var sw = Stopwatch.StartNew();
			var result = new CommentLanguageDecisionResult();

			if (string.IsNullOrWhiteSpace(commentText))
				return result;

			// Быстрая отсечка: если нет ни одной буквы — сразу английский за 0 мс!
			if (!System.Text.RegularExpressions.Regex.IsMatch(commentText, @"\p{L}"))
			{
				sw.Stop();
				result.IsSuccess = true;
				result.IsRussian = false;
				result.IsRussianProb = 0.0;
				result.ElapsedMs = sw.ElapsedMilliseconds;
				return result;
			}

			bool fallbackIsRussian = System.Text.RegularExpressions.Regex.IsMatch(commentText, @"[а-яА-ЯёЁ]");
			result.IsRussian = fallbackIsRussian;

			if (string.IsNullOrWhiteSpace(_apiKey))
			{
				result.ErrorMessage = "Missing API key";
				return result;
			}

			var questions = new
			{
				is_russian = new
				{
					type = "noul",
					instructions = "Is this social media comment written in the Russian language (including Cyrillic Russian or Russian written in Latin transliteration like 'privet', 'krasotka', 'spasibo')? " +
								   "Answer TRUE ONLY if the language is Russian. " +
								   "Answer FALSE for English, Ukrainian, Belarusian, Spanish, or any other language, as well as emoji-only or symbol-only comments."
				}
			};

			var call = await SendDecisionWithFallbackAsync(commentText, questions, ct);
			result.ElapsedMs = call.ElapsedMs;
			result.ModelName = call.UsedModel;

			if (call.Response?.Answers != null && call.Response.Answers.TryGetValue("is_russian", out var ans))
			{
				result.IsRussianProb = ans.Noul ?? (fallbackIsRussian ? 1.0 : 0.0);
				result.IsRussian = result.IsRussianProb >= 0.60;
				result.InputTokens = call.Response.Usage?.TotalInputTokens ?? 0;
				result.IsSuccess = true;
			}
			else
			{
				result.ErrorMessage = call.ErrorMessage;
			}

			return result;
		}

		private async Task<(DecisionsApiResponse? Response, string? UsedModel, long ElapsedMs, string? ErrorMessage)> SendDecisionWithFallbackAsync(
			string input,
			object questions,
			CancellationToken ct)
		{
			var sw = Stopwatch.StartNew();
			string? lastError = null;

			bool v2InCooldown = DateTime.UtcNow.Ticks < Volatile.Read(ref _v2CooldownUntilUtcTicks);

			// 1. ПРОБУЕМ GEMINI DECISION 2 (если не в кулдауне)
			if (!v2InCooldown)
			{
				var (respV2, statusV2, errV2, isNetErrV2) = await SendSingleRequestAsync(PrimaryModel, input, questions, ct);
				if (respV2?.Answers != null)
				{
					sw.Stop();
					return (respV2, PrimaryModel, sw.ElapsedMilliseconds, null);
				}

				if (ct.IsCancellationRequested)
				{
					sw.Stop();
					return (null, null, sw.ElapsedMilliseconds, "Operation canceled by caller");
				}

				lastError = errV2;

				// Если поймали 429 (лимит) или 404 — ставим v2 на паузу, чтобы не терять мс на каждом следующем сообщении
				if (statusV2 == HttpStatusCode.TooManyRequests)
				{
					Volatile.Write(ref _v2CooldownUntilUtcTicks, DateTime.UtcNow.AddSeconds(60).Ticks);
				}
				else if (statusV2 == HttpStatusCode.NotFound)
				{
					Volatile.Write(ref _v2CooldownUntilUtcTicks, DateTime.UtcNow.AddMinutes(5).Ticks);
				}

				// При неверном ключе (401/403) фоллбэк бессмысленен
				if (statusV2 is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
				{
					sw.Stop();
					return (null, null, sw.ElapsedMilliseconds, lastError);
				}

				_logger.LogWarning("⚠️ [{Primary}] Не сработал ({Reason}). Переключаемся на {Fallback}...",
					PrimaryModel, isNetErrV2 ? errV2 : $"HTTP {(int?)statusV2}: {errV2}", FallbackModel);
			}

			// 2. ФОЛЛБЭК НА GEMINI DECISION 1 (до 2 попыток на случай обрыва соединения)
			for (int attempt = 1; attempt <= 2; attempt++)
			{
				var (respV1, statusV1, errV1, isNetErrV1) = await SendSingleRequestAsync(FallbackModel, input, questions, ct);
				if (respV1?.Answers != null)
				{
					sw.Stop();
					return (respV1, FallbackModel, sw.ElapsedMilliseconds, null);
				}

				if (ct.IsCancellationRequested)
				{
					sw.Stop();
					return (null, null, sw.ElapsedMilliseconds, "Operation canceled by caller");
				}

				lastError = errV1;

				bool canRetryV1 = attempt < 2 && (
					isNetErrV1 ||
					statusV1 == HttpStatusCode.TooManyRequests ||
					statusV1 == HttpStatusCode.RequestTimeout ||
					(statusV1.HasValue && (int)statusV1.Value >= 500));

				if (canRetryV1)
				{
					await Task.Delay(150, ct);
					continue;
				}

				break;
			}

			sw.Stop();
			_logger.LogWarning("⚠️ [Gemini Decision] Обе модели (v2 и v1) не ответили: {Err}. Используем Fail-Open.", lastError);
			return (null, null, sw.ElapsedMilliseconds, lastError);
		}

		private async Task<(DecisionsApiResponse? Response, HttpStatusCode? StatusCode, string? Error, bool IsNetworkError)> SendSingleRequestAsync(
			string modelName,
			string input,
			object questions,
			CancellationToken ct)
		{
			using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			attemptCts.CancelAfter(AttemptTimeout);

			try
			{
				var payload = new
				{
					model = modelName,
					input,
					questions
				};

				using var req = new HttpRequestMessage(HttpMethod.Post, "v1beta/decisions");
				req.Headers.Add("x-goog-api-key", _apiKey);
				req.Content = JsonContent.Create(payload);

				using var resp = await _httpClient.SendAsync(req, attemptCts.Token);

				if (!resp.IsSuccessStatusCode)
				{
					var errBody = await resp.Content.ReadAsStringAsync(attemptCts.Token);
					return (null, resp.StatusCode, $"HTTP {(int)resp.StatusCode}: {errBody}", false);
				}

				var apiResp = await resp.Content.ReadFromJsonAsync<DecisionsApiResponse>(cancellationToken: attemptCts.Token);
				if (apiResp?.Answers == null)
				{
					return (null, resp.StatusCode, "Empty answers payload", false);
				}

				return (apiResp, resp.StatusCode, null, false);
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				return (null, null, "Operation canceled by caller", false);
			}
			catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
			{
				return (null, null, ex.Message, true);
			}
			catch (Exception ex)
			{
				return (null, null, ex.Message, false);
			}
		}

		private class DecisionsApiResponse
		{
			[JsonPropertyName("answers")]
			public Dictionary<string, DecisionAnswerItem>? Answers { get; set; }

			[JsonPropertyName("usage")]
			public DecisionUsageInfo? Usage { get; set; }
		}

		private class DecisionAnswerItem
		{
			[JsonPropertyName("type")]
			public string? Type { get; set; }

			[JsonPropertyName("noul")]
			public double? Noul { get; set; }

			[JsonPropertyName("confidence")]
			public double? Confidence { get; set; }
		}

		private class DecisionUsageInfo
		{
			[JsonPropertyName("total_input_tokens")]
			public int TotalInputTokens { get; set; }
		}
	}
}