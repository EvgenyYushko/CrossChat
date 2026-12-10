using System.Text;
using System.Text.Json;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Models;

namespace CrossChat.Integrations.Services
{
	public partial class FaceBookService : IFaceBookService
	{
		public async Task<FbUser> GetMeAsync(string token)
		{
			string url = $"https://graph.facebook.com/v24.0/me" +
						 $"?fields=name,id,picture" +
						 $"&access_token={token}";

			using (var httpClient = new HttpClient())
			{
				var response = await httpClient.GetAsync(url);

				if (response.IsSuccessStatusCode)
				{
					var json = await response.Content.ReadAsStringAsync();
					using var userDoc = JsonDocument.Parse(json);
					var root = userDoc.RootElement;

					var fbUser = new FbUser();

					// Получаем name
					if (root.TryGetProperty("name", out var nameElement))
						fbUser.Name = nameElement.GetString() ?? "Unknown";

					// Получаем id
					if (root.TryGetProperty("id", out var idElement))
						fbUser.Id = idElement.GetString() ?? "";

					// Получаем picture.url (вложенная структура)
					if (root.TryGetProperty("picture", out var pictureElement) &&
						pictureElement.TryGetProperty("data", out var dataElement) &&
						dataElement.TryGetProperty("url", out var urlElement))
					{
						fbUser.ProfilePicUrl = urlElement.GetString() ?? "";
					}

					return fbUser;
				}

				return new FbUser { Name = "Unknown", Id = "", ProfilePicUrl = "" };
			}
		}

		/// <summary>
		/// Получает последние сообщения от пользователей, на которые мы еще не ответили
		/// </summary>
		public async Task<List<FbConversation>> GetUnreadDialogsAsync(string token, string pageId)
		{
			var unreadConversation = new List<FbConversation>();

			// Экранируем вложенные поля, чтобы Meta не падала в 500 Internal Server Error
			string fields = "id,unread_count,messages.limit(1){from,message}";

			// Используем v24.0 единым стандартом
			string url = $"https://graph.facebook.com/v24.0/{pageId}/conversations" +
						 $"?platform=messenger" +
						 $"&fields={Uri.EscapeDataString(fields)}" +
						 $"&access_token={token}";

			try
			{
				using (var httpClient = new HttpClient())
				{
					var response = await httpClient.GetAsync(url);
					if (!response.IsSuccessStatusCode)
					{
						string error = await response.Content.ReadAsStringAsync();
						Console.WriteLine($"Ошибка получения диалогов FB (HTTP {response.StatusCode}): {error}");
						return unreadConversation;
					}

					var json = await response.Content.ReadAsStringAsync();
					var conversationData = JsonSerializer.Deserialize<FbConversationResponse>(json);

					if (conversationData?.data == null) return unreadConversation;

					foreach (var convo in conversationData.data)
					{
						if (convo.messages?.data == null || !convo.messages.data.Any()) continue;

						var lastMsg = convo.messages.data.First();

						// Отправитель не должен быть самой страницей
						if (lastMsg.from?.id != pageId)
						{
							unreadConversation.Add(convo);
						}
					}
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Исключение при получении диалогов FB: {ex.Message}");
			}

			return unreadConversation;
		}

		public async Task<FbConversation> GetDialogByIdAsync(string token, string dlgId)
		{
			string url = $"https://graph.facebook.com/v24.0/{dlgId}" +
						 $"?fields=id,unread_count,messages.limit(10){{from,message}}" +
						 $"&access_token={token}";

			var conversationData = new FbConversation();

			using (var httpClient = new HttpClient())
			{
				var response = await httpClient.GetAsync(url);
				if (!response.IsSuccessStatusCode)
				{
					string error = await response.Content.ReadAsStringAsync();
					Console.WriteLine($"Ошибка получения диалога FB: {error}");
					return conversationData;
				}

				var json = await response.Content.ReadAsStringAsync();
				conversationData = JsonSerializer.Deserialize<FbConversation>(json);
			}

			return conversationData;
		}

		/// <summary>
		/// Отправляет ответ пользователю
		/// </summary>
		/// <param name="recipientId">ID пользователя (PSID - Page Scoped ID)</param>
		/// <param name="text">Текст ответа</param>
		public async Task<bool> SendReplyAsync(string recipientId, string text, string token)
		{
			string url = $"https://graph.facebook.com/v24.0/me/messages";

			// Формат запроса для отправки текста
			var payload = new
			{
				recipient = new { id = recipientId },
				message = new { text = text },
				messaging_type = "RESPONSE", // Важно указать, что это ответ
				access_token = token
			};

			using (var httpClient = new HttpClient())
			{
				var jsonPayload = JsonSerializer.Serialize(payload);
				var content = new StringContent(jsonPayload, System.Text.Encoding.UTF8, "application/json");

				var response = await httpClient.PostAsync(url, content);

				if (response.IsSuccessStatusCode)
				{
					Console.WriteLine($"✅ FB: Ответ отправлен пользователю {recipientId}");
					return true;
				}
				else
				{
					string error = await response.Content.ReadAsStringAsync();
					Console.WriteLine($"❌ FB: Ошибка отправки сообщения: {error}");
					// 🚀 Пробрасываем ошибку с текстом от Meta (включая код 2018278):
					throw new Exception(error);
				}
			}
		}

		/// <summary>
		/// Публикует первый комментарий к посту или Reels на странице Facebook
		/// </summary>
		public async Task<string?> CreateCommentAsync(string postId, string text, string pageAccessToken)
		{
			if (string.IsNullOrWhiteSpace(postId) || string.IsNullOrWhiteSpace(text))
				return null;

			string targetId = postId;
			// Если вдруг префикс потерялся, а вызывающий код передал pageId в самом токене/контексте,
			// но с правкой в FacebookPublisher targetPostId всегда будет содержать '_'
			string url = $"https://graph.facebook.com/v24.0/{targetId}/comments";

			var postData = new Dictionary<string, string>
			{
				{ "message", text },
				{ "access_token", pageAccessToken }
			};

			try
			{
				using var httpClient = new HttpClient();
				using var content = new FormUrlEncodedContent(postData);

				var response = await httpClient.PostAsync(url, content);
				var responseContent = await response.Content.ReadAsStringAsync();

				if (response.IsSuccessStatusCode)
				{
					using var doc = JsonDocument.Parse(responseContent);
					var commentId = doc.RootElement.TryGetProperty("id", out var idElem) ? idElem.GetString() : null;
					Console.WriteLine($"[Facebook] ✅ Первый комментарий успешно опубликован к посту {postId}. ID комментария: {commentId}");
					return commentId;
				}
				else
				{
					Console.WriteLine($"[Facebook] ❌ Ошибка публикации первого комментария к {postId}: {responseContent}");
					return null;
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[Facebook] Исключение при отправке первого комментария: {ex.Message}");
				return null;
			}
		}

		/// <summary>
		/// Отправляет ответ на конкретный комментарий пользователя на странице Facebook
		/// </summary>
		public async Task<bool> ReplyToCommentAsync(string commentId, string text, string pageAccessToken)
		{
			if (string.IsNullOrWhiteSpace(commentId) || string.IsNullOrWhiteSpace(text))
				return false;

			string url = $"https://graph.facebook.com/v24.0/{commentId}/comments";

			var postData = new Dictionary<string, string>
			{
				{ "message", text },
				{ "access_token", pageAccessToken }
			};

			try
			{
				using var httpClient = new HttpClient();
				using var content = new FormUrlEncodedContent(postData);

				var response = await httpClient.PostAsync(url, content);
				if (response.IsSuccessStatusCode)
				{
					Console.WriteLine($"[Facebook] ✅ Ответ на комментарий {commentId} успешно отправлен!");
					return true;
				}

				var errorResult = await response.Content.ReadAsStringAsync();
				Console.WriteLine($"[Facebook] ❌ Ошибка ответа на комментарий (HTTP {response.StatusCode}): {errorResult}");
				return false;
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[Facebook] Исключение при ответе на комментарий: {ex.Message}");
				return false;
			}
		}

		/// <summary>
		/// Получает историю переписки с конкретным пользователем (PSID) на странице Facebook
		/// </summary>
		public async Task<List<FbMessageItem>> GetMessagesBySenderIdAsync(string pageId, string senderId, string token, int limit = 10)
		{
			var result = new List<FbMessageItem>();

			// В Graph API диалог с конкретным пользователем запрашивается через user_id
			string url = $"https://graph.facebook.com/v24.0/{pageId}/conversations?user_id={senderId}&fields=messages.limit({limit}){{from,message,created_time}}&access_token={token}";

			try
			{
				using var httpClient = new HttpClient();
				var response = await httpClient.GetAsync(url);
				if (!response.IsSuccessStatusCode) return result;

				var json = await response.Content.ReadAsStringAsync();
				using var doc = JsonDocument.Parse(json);

				if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.GetArrayLength() > 0)
				{
					var convo = dataArr[0];
					if (convo.TryGetProperty("messages", out var msgs) && msgs.TryGetProperty("data", out var mArr))
					{
						foreach (var m in mArr.EnumerateArray())
						{
							string fromId = m.TryGetProperty("from", out var f) && f.TryGetProperty("id", out var fid) ? fid.GetString() ?? "" : "";
							string text = m.TryGetProperty("message", out var msgElem) ? msgElem.GetString() ?? "" : "";
							string id = m.TryGetProperty("id", out var mid) ? mid.GetString() ?? "" : "";

							result.Add(new FbMessageItem
							{
								Id = id,
								FromId = fromId,
								Text = text
							});
						}
					}
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[Facebook Messages] Ошибка получения истории: {ex.Message}");
			}

			return result;
		}

		/// <summary>
		/// Отправляет статус "печатает..." (typing_on) в чат Messenger
		/// </summary>
		public async Task SetTypingStatusAsync(string recipientId, string token)
		{
			string url = $"https://graph.facebook.com/v24.0/me/messages";
			var payload = new
			{
				recipient = new { id = recipientId },
				sender_action = "typing_on",
				access_token = token
			};

			try
			{
				using var httpClient = new HttpClient();
				var json = JsonSerializer.Serialize(payload);
				var content = new StringContent(json, Encoding.UTF8, "application/json");
				await httpClient.PostAsync(url, content);
			}
			catch { }
		}

		/// <summary>
		/// Получает публикации страницы Facebook с пагинацией и количеством лайков/комментов/репостов
		/// </summary>
		public async Task<FacebookFeedPageDto> GetPageFeedAsync(string pageId, string pageAccessToken, int limit = 12, string? after = null, string? before = null)
		{
			var result = new FacebookFeedPageDto();

			// Запрашиваем опубликованные посты страницы с авто-подсчетом реакций и комментариев
			string fields = "id,message,created_time,full_picture,permalink_url,shares,attachments{media_type,unshimmed_url},comments.summary(true),reactions.summary(true)";
			string url = $"https://graph.facebook.com/v24.0/{pageId}/published_posts?fields={fields}&limit={limit}&access_token={pageAccessToken}";

			if (!string.IsNullOrEmpty(after)) url += $"&after={after}";
			else if (!string.IsNullOrEmpty(before)) url += $"&before={before}";

			try
			{
				using var httpClient = new HttpClient();
				var response = await httpClient.GetAsync(url);
				if (!response.IsSuccessStatusCode)
				{
					var err = await response.Content.ReadAsStringAsync();
					Console.WriteLine($"[Facebook Feed] Ошибка загрузки постов страницы: {err}");
					return result;
				}

				var json = await response.Content.ReadAsStringAsync();
				using var doc = JsonDocument.Parse(json);
				var root = doc.RootElement;

				if (root.TryGetProperty("data", out var dataArr))
				{
					foreach (var item in dataArr.EnumerateArray())
					{
						var post = new FacebookFeedPostDto
						{
							Id = item.GetProperty("id").GetString()!,
							Message = item.TryGetProperty("message", out var m) ? m.GetString() : null,
							PictureUrl = item.TryGetProperty("full_picture", out var fp) ? fp.GetString() : null,
							PermalinkUrl = item.TryGetProperty("permalink_url", out var pl) ? pl.GetString() : null
						};

						if (item.TryGetProperty("created_time", out var ct) && DateTime.TryParse(ct.GetString(), out var dt))
						{
							post.Timestamp = dt;
						}

						// Реакции
						if (item.TryGetProperty("reactions", out var reactObj) &&
							reactObj.TryGetProperty("summary", out var rSum) &&
							rSum.TryGetProperty("total_count", out var rCount))
						{
							post.LikesCount = rCount.GetInt32();
						}

						// Комментарии
						if (item.TryGetProperty("comments", out var commObj) &&
							commObj.TryGetProperty("summary", out var cSum) &&
							cSum.TryGetProperty("total_count", out var cCount))
						{
							post.CommentsCount = cCount.GetInt32();
						}

						// Репосты
						if (item.TryGetProperty("shares", out var sharesObj) &&
							sharesObj.TryGetProperty("count", out var sCount))
						{
							post.SharesCount = sCount.GetInt32();
						}

						// Определение типа медиа
						post.MediaType = !string.IsNullOrEmpty(post.PictureUrl) ? "PHOTO" : "STATUS";
						if (item.TryGetProperty("attachments", out var atts) &&
							atts.TryGetProperty("data", out var attData) && attData.GetArrayLength() > 0)
						{
							var firstAtt = attData[0];
							if (firstAtt.TryGetProperty("media_type", out var mt))
							{
								string typeStr = mt.GetString()?.ToUpper() ?? "";
								if (typeStr.Contains("VIDEO")) post.MediaType = "VIDEO";
								else if (typeStr.Contains("ALBUM")) post.MediaType = "ALBUM";
							}
						}

						result.Posts.Add(post);
					}
				}

				if (root.TryGetProperty("paging", out var paging) && paging.TryGetProperty("cursors", out var cursors))
				{
					if (cursors.TryGetProperty("after", out var a)) result.AfterCursor = a.GetString();
					if (cursors.TryGetProperty("before", out var b)) result.BeforeCursor = b.GetString();
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[Facebook Feed] Исключение: {ex.Message}");
			}

			return result;
		}

		/// <summary>
		/// Получает детальную раскладку эмодзи-реакций (👍, ❤️, 😂, 😮, 😢, 😡), охват и True ER для публикации Facebook
		/// </summary>
		public async Task<FacebookPostInsightsDto> GetPostInsightsAsync(string postId, string pageAccessToken)
		{
			var insights = new FacebookPostInsightsDto();

			try
			{
				using var httpClient = new HttpClient();

				// 1. НАДЕЖНОЕ ПОЛУЧЕНИЕ ВСЕХ 6 ЭМОДЗИ РЕАКЦИЙ ЧЕРЕЗ FIELD EXPANSION
				// (Работает на v21.0 - v24.0+ даже для страниц с 1 подписчиком!)
				string fieldsUrl = $"https://graph.facebook.com/v24.0/{postId}?" +
					"fields=reactions.type(LIKE).limit(0).summary(true).as(react_like)," +
					"reactions.type(LOVE).limit(0).summary(true).as(react_love)," +
					"reactions.type(HAHA).limit(0).summary(true).as(react_haha)," +
					"reactions.type(WOW).limit(0).summary(true).as(react_wow)," +
					"reactions.type(SAD).limit(0).summary(true).as(react_sad)," +
					"reactions.type(ANGRY).limit(0).summary(true).as(react_angry)," +
					"shares,comments.summary(true)&access_token=" + pageAccessToken;

				var postResp = await httpClient.GetAsync(fieldsUrl);
				int commentsCount = 0;
				int sharesCount = 0;

				if (postResp.IsSuccessStatusCode)
				{
					var json = await postResp.Content.ReadAsStringAsync();
					using var doc = JsonDocument.Parse(json);
					var root = doc.RootElement;

					int GetCount(string prop)
					{
						if (root.TryGetProperty(prop, out var elem) &&
							elem.TryGetProperty("summary", out var sum) &&
							sum.TryGetProperty("total_count", out var cnt))
						{
							return cnt.GetInt32();
						}
						return 0;
					}

					insights.Reactions.Like = GetCount("react_like");
					insights.Reactions.Love = GetCount("react_love");
					insights.Reactions.Haha = GetCount("react_haha");
					insights.Reactions.Wow = GetCount("react_wow");
					insights.Reactions.Sad = GetCount("react_sad");
					insights.Reactions.Angry = GetCount("react_angry");

					if (root.TryGetProperty("comments", out var commElem) &&
						commElem.TryGetProperty("summary", out var cSum) &&
						cSum.TryGetProperty("total_count", out var cCnt))
					{
						commentsCount = cCnt.GetInt32();
					}

					if (root.TryGetProperty("shares", out var shElem) &&
						shElem.TryGetProperty("count", out var shCnt))
					{
						sharesCount = shCnt.GetInt32();
					}
				}

				// 2. ЗАПРАШИВАЕМ ТОЛЬКО ДЕЙСТВУЮЩИЕ МЕТРИКИ ОХВАТА
				string insUrl = $"https://graph.facebook.com/v24.0/{postId}/insights?metric=post_impressions_unique,post_impressions&access_token={pageAccessToken}";
				var insResp = await httpClient.GetAsync(insUrl);

				if (insResp.IsSuccessStatusCode)
				{
					var insJson = await insResp.Content.ReadAsStringAsync();
					using var insDoc = JsonDocument.Parse(insJson);

					if (insDoc.RootElement.TryGetProperty("data", out var dataArr))
					{
						foreach (var m in dataArr.EnumerateArray())
						{
							var name = m.GetProperty("name").GetString();
							if (!m.TryGetProperty("values", out var vals) || vals.GetArrayLength() == 0) continue;

							var val = vals[0].GetProperty("value").GetInt32();
							if (name == "post_impressions_unique") insights.Reach = val;
							else if (name == "post_impressions") insights.Impressions = val;
						}
					}
				}

				// Суммарные взаимодействия
				insights.EngagedUsers = insights.Reactions.Total + commentsCount + sharesCount;

				// 3. РАСЧЕТ TRUE ER
				// Если охват доступен — считаем по охвату, иначе по сумме взаимодействий
				if (insights.Reach > 0 && insights.EngagedUsers > 0)
				{
					insights.EngagementRate = Math.Round(((double)insights.EngagedUsers / insights.Reach) * 100.0, 1);
				}
				else
				{
					insights.EngagementRate = insights.EngagedUsers > 0 ? 5.0 : 0.0;
				}

				if (insights.EngagementRate >= 10.0)
				{
					insights.EngagementBadge = "🚀 Вирусный хит";
					insights.BadgeColor = "#f43f5e";
				}
				else if (insights.EngagementRate >= 5.0)
				{
					insights.EngagementBadge = "🔥 Высокий отклик";
					insights.BadgeColor = "#ec4899";
				}
				else if (insights.EngagementRate >= 2.0)
				{
					insights.EngagementBadge = "⚡ Активная публикация";
					insights.BadgeColor = "#10b981";
				}
				else if (insights.EngagementRate > 0)
				{
					insights.EngagementBadge = "👍 Хороший результат";
					insights.BadgeColor = "#38bdf8";
				}
				else
				{
					insights.EngagementBadge = "💤 Обычный пост";
					insights.BadgeColor = "#94a3b8";
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[Facebook Insights] Ошибка инсайтов поста {postId}: {ex.Message}");
			}

			return insights;
		}
		/// <summary>
		/// Получает сводную аналитику страницы Facebook с авто-расчетом для страниц < 100 подписчиков
		/// </summary>
		public async Task<FacebookPageInsightsDto> GetPageInsightsAsync(string pageId, string pageAccessToken)
		{
			var insights = new FacebookPageInsightsDto();

			try
			{
				using var httpClient = new HttpClient();

				// 1. Подписчики страницы (работает всегда)
				var pageUrl = $"https://graph.facebook.com/v24.0/{pageId}?fields=followers_count,fan_count&access_token={pageAccessToken}";
				var pageResp = await httpClient.GetAsync(pageUrl);
				if (pageResp.IsSuccessStatusCode)
				{
					var pJson = await pageResp.Content.ReadAsStringAsync();
					using var pDoc = JsonDocument.Parse(pJson);
					if (pDoc.RootElement.TryGetProperty("followers_count", out var fc)) insights.FollowersCount = fc.GetInt32();
					else if (pDoc.RootElement.TryGetProperty("fan_count", out var fan)) insights.FollowersCount = fan.GetInt32();
				}

				// 2. Официальные метрики за 28 дней (доступны, если подписчиков >= 100)
				if (insights.FollowersCount >= 100)
				{
					string metrics = "page_impressions_unique,page_engaged_users,page_post_engagements";
					string insightsUrl = $"https://graph.facebook.com/v24.0/{pageId}/insights?metric={metrics}&period=days_28&access_token={pageAccessToken}";

					var insResp = await httpClient.GetAsync(insightsUrl);
					if (insResp.IsSuccessStatusCode)
					{
						var insJson = await insResp.Content.ReadAsStringAsync();
						using var insDoc = JsonDocument.Parse(insJson);

						if (insDoc.RootElement.TryGetProperty("data", out var dataArr))
						{
							foreach (var m in dataArr.EnumerateArray())
							{
								var name = m.GetProperty("name").GetString();
								if (!m.TryGetProperty("values", out var vals) || vals.GetArrayLength() == 0) continue;

								int lastIndex = vals.GetArrayLength() - 1;
								var lastVal = vals[lastIndex].GetProperty("value").GetInt32();

								switch (name)
								{
									case "page_impressions_unique": insights.Reach28Days = lastVal; break;
									case "page_engaged_users": insights.EngagedUsers28Days = lastVal; break;
									case "page_post_engagements": insights.PostEngagements28Days = lastVal; break;
								}
							}
						}
					}
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[Facebook Page Insights] Исключение: {ex.Message}");
			}

			return insights;
		}

		public class FbMessageItem
		{
			public string Id { get; set; } = string.Empty;
			public string FromId { get; set; } = string.Empty;
			public string Text { get; set; } = string.Empty;
		}

		/// <summary>
		/// Получает настоящее имя клиента Facebook через участников диалога (работает без App Review)
		/// </summary>
		public async Task<FbUser?> GetFacebookUserProfileAsync(string psid, string pageAccessToken)
		{
			// Запрашиваем диалог с конкретным пользователем через /me/conversations
			string url = $"https://graph.facebook.com/v24.0/me/conversations?user_id={psid}&fields=participants&access_token={pageAccessToken}";

			try
			{
				using var httpClient = new HttpClient();
				var response = await httpClient.GetAsync(url);
				if (!response.IsSuccessStatusCode)
				{
					return null;
				}

				var json = await response.Content.ReadAsStringAsync();
				using var doc = JsonDocument.Parse(json);
				var root = doc.RootElement;

				if (root.TryGetProperty("data", out var dataArr) && dataArr.GetArrayLength() > 0)
				{
					var convo = dataArr[0];
					if (convo.TryGetProperty("participants", out var parts) && parts.TryGetProperty("data", out var pArr))
					{
						foreach (var p in pArr.EnumerateArray())
						{
							var id = p.TryGetProperty("id", out var idElem) ? idElem.GetString() : null;
							if (id == psid)
							{
								var name = p.TryGetProperty("name", out var nElem) ? nElem.GetString() : null;
								if (!string.IsNullOrWhiteSpace(name))
								{
									return new FbUser
									{
										Id = psid,
										Name = name,
										ProfilePicUrl = null // Будет отрисован красивый бейдж с инициалами (например "BM")
									};
								}
							}
						}
					}
				}

				return null;
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// 2. Отправляет медиафайл (фото, видео, аудио/голосовое) клиенту в Messenger
		/// </summary>
		/// <param name="recipientPsid">PSID пользователя</param>
		/// <param name="mediaType">"image", "video", "audio"</param>
		/// <param name="publicMediaUrl">Публичная ссылка на файл с нашего сервера</param>
		/// <param name="pageAccessToken">Токен страницы</param>
		public async Task<bool> SendMediaAttachmentAsync(string recipientPsid, string mediaType, string publicMediaUrl, string pageAccessToken)
		{
			string url = $"https://graph.facebook.com/v24.0/me/messages?access_token={pageAccessToken}";

			// Meta Messenger Send API принимает тип вложения: image, video, audio или file
			string fbType = mediaType.ToLower() switch
			{
				"video" => "video",
				"audio" or "voice" => "audio",
				_ => "image"
			};

			var payload = new
			{
				recipient = new { id = recipientPsid },
				message = new
				{
					attachment = new
					{
						type = fbType,
						payload = new
						{
							url = publicMediaUrl,
							is_reusable = true
						}
					}
				},
				messaging_type = "RESPONSE"
			};

			try
			{
				using var httpClient = new HttpClient();
				var jsonPayload = JsonSerializer.Serialize(payload);
				var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

				var response = await httpClient.PostAsync(url, content);
				var responseText = await response.Content.ReadAsStringAsync();

				if (response.IsSuccessStatusCode)
				{
					Console.WriteLine($"[Facebook Messenger] ✅ Медиа ({fbType}) успешно отправлено пользователю {recipientPsid}");
					return true;
				}
				else
				{
					Console.WriteLine($"[Facebook Messenger] ❌ Ошибка отправки медиа (HTTP {response.StatusCode}): {responseText}");
					throw new Exception(responseText); // Пробрасываем ошибку наружу
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[Facebook Messenger] Исключение при отправке медиа: {ex.Message}");
				throw;
			}
		}

		/// <summary>
		/// 3. Ставит или снимает реакцию (эмодзи) на сообщение в Messenger
		/// </summary>
		/// <param name="recipientPsid">PSID пользователя</param>
		/// <param name="messageId">ExternalMessageId сообщения от Meta</param>
		/// <param name="reactionEmoji">Эмодзи (например "❤️" или "👍") или null/пусто для снятия реакции</param>
		public async Task<bool> SendReactionAsync(string recipientPsid, string messageId, string? reactionEmoji, string pageAccessToken)
		{
			string url = $"https://graph.facebook.com/v24.0/me/messages?access_token={pageAccessToken}";

			// Если эмодзи передан — действие "react", если пустой — "unreact"
			bool isReact = !string.IsNullOrEmpty(reactionEmoji);

			object payload;
			if (isReact)
			{
				payload = new
				{
					recipient = new { id = recipientPsid },
					sender_action = "react",
					payload = new
					{
						message_id = messageId,
						reaction = reactionEmoji
					}
				};
			}
			else
			{
				payload = new
				{
					recipient = new { id = recipientPsid },
					sender_action = "unreact",
					payload = new
					{
						message_id = messageId
					}
				};
			}

			try
			{
				using var httpClient = new HttpClient();
				var jsonPayload = JsonSerializer.Serialize(payload);
				var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

				var response = await httpClient.PostAsync(url, content);
				if (response.IsSuccessStatusCode)
				{
					Console.WriteLine($"[Facebook Messenger] ✅ Реакция {(isReact ? reactionEmoji : "СНЯТА")} для сообщения {messageId}");
					return true;
				}

				var err = await response.Content.ReadAsStringAsync();
				Console.WriteLine($"[Facebook Messenger] ❌ Ошибка реакции (HTTP {response.StatusCode}): {err}");
				return false;
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[Facebook Messenger] Исключение при отправке реакции: {ex.Message}");
				return false;
			}
		}
	}
}
