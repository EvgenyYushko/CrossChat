using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrossChat.Integrations.Models;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using static CrossChat.Infrastructure.Helpers.StoryOverlayHelper;
using static CrossChat.Integrations.Helpers.TimeZoneHelper;
using File = System.IO.File;

namespace CrossChat.Integrations.Services;

public partial class InstagramService
{
	public async Task<CreateMediaResult> CreateMediaAsync(List<string> base64Strings, string accessToken, string caption = null, string? locationId = null,
		bool isAiGenerated = false)
	{
		if (base64Strings == null || base64Strings.Count == 0)
			throw new ArgumentException("Список изображений не может быть пустым");

		_logger.LogInformation("CreateMediaAsync - Start");
		CleanupOldTempFiles();
		var tempFilesTracker = new List<string>();

		try
		{
			ContainerResult containerResult;

			if (base64Strings.Count == 1)
			{
				containerResult = await CreateSingleMediaContainerAsync(base64Strings[0], caption, tempFilesTracker, accessToken, locationId, isAiGenerated);
			}
			else if (base64Strings.Count <= 10)
			{
				containerResult = await CreateCarouselContainerAsync(base64Strings, caption, tempFilesTracker, accessToken, locationId, isAiGenerated);
			}
			else
			{
				throw new ArgumentException("Instagram позволяет не более 10 медиа в одном посте");
			}

			if (containerResult == null || string.IsNullOrEmpty(containerResult.Id))
				throw new Exception("Не удалось создать контейнер");

			_logger.LogInformation($"Контейнер создан: {containerResult.Id}");

			var isReady = await WaitForMediaReadyAsync(containerResult.Id, accessToken);
			if (!isReady)
			{
				throw new Exception($"Медиа {containerResult.Id} не готово к публикации после ожидания");
			}

			var container = await PublishContainerAsync(containerResult.Id, accessToken);
			container.ExternalContentUrl = containerResult.ExternalContentUrl;
			return container;
		}
		finally
		{
			foreach (var localPath in tempFilesTracker)
			{
				try { if (File.Exists(localPath)) File.Delete(localPath); } catch { }
			}
		}
	}

	private async Task<bool> WaitForMediaReadyAsync(string containerId, string accessToken, int maxWaitSeconds = 120)
	{
		_logger.LogInformation($"Ожидаем готовности медиа {containerId}...");

		var startTime = DateTimeNow;

		while (DateTimeNow - startTime < TimeSpan.FromSeconds(maxWaitSeconds))
		{
			try
			{
				// ЗАПРАШИВАЕМ error_message, ЧТОБЫ ЗНАТЬ ТОЧНУЮ ПРИЧИНУ:
				var statusUrl = $"{containerId}?fields=status_code,status,error_message&access_token={accessToken}";
				var response = await _httpClient.GetAsync(statusUrl);
				var json = await response.Content.ReadAsStringAsync();

				_logger.LogInformation($"Статус ответ: {json}");

				if (response.IsSuccessStatusCode)
				{
					using var doc = JsonDocument.Parse(json);
					var root = doc.RootElement;

					var statusCode = root.TryGetProperty("status_code", out var sc) ? sc.GetString() : null;
					var status = root.TryGetProperty("status", out var s) ? s.GetString() : null;
					var errorMsg = root.TryGetProperty("error_message", out var em) ? em.GetString() : null;

					_logger.LogInformation($"Статус: {status}, Status Code: {statusCode}");

					if (statusCode == "FINISHED" || status == "FINISHED")
					{
						_logger.LogInformation($"✅ Получен статус FINISHED, ждем 15 секунд перед публикацией...");
						await Task.Delay(15000);
						_logger.LogInformation($"✅ Медиа {containerId} готово к публикации!");
						return true;
					}
					else if (statusCode == "ERROR" || status == "ERROR")
					{
						_logger.LogError($"❌ Медиа {containerId} завершилось с ошибкой. Причина от Meta: {errorMsg}");
						return false;
					}

					_logger.LogInformation($"⏳ Медиа {containerId} еще обрабатывается...");
				}
				else
				{
					_logger.LogError($"Ошибка запроса статуса: {json}");
				}

				await Task.Delay(3000);
			}
			catch (Exception ex)
			{
				_logger.LogError($"Ошибка при проверке статуса: {ex.Message}");
				await Task.Delay(3000);
			}
		}

		_logger.LogInformation($"⏰ Таймаут ожидания медиа {containerId}");
		return false;
	}

	/// <summary>
	/// Опубликовать контейнер с медиа
	/// </summary>
	private async Task<CreateMediaResult> PublishContainerAsync(string containerId, string accessToken)
	{
		try
		{
			_logger.LogInformation($"Публикуем контейнер: {containerId}");

			var publishUrl = $"me/media_publish?creation_id={containerId}&access_token={accessToken}";
			var response = await _httpClient.PostAsync(publishUrl, null);
			var json = await response.Content.ReadAsStringAsync();

			_logger.LogInformation($"Ответ публикации: {json}");

			if (!response.IsSuccessStatusCode)
			{
				throw new HttpRequestException($"Ошибка публикации: {json}");
			}

			using var doc = JsonDocument.Parse(json);
			var mediaId = doc.RootElement.GetProperty("id").GetString();

			_logger.LogInformation($"✅ Пост успешно опубликован! ID: {mediaId}");

			return new CreateMediaResult
			{
				Id = mediaId,
				Success = true
			};
		}
		catch (Exception ex)
		{
			_logger.LogError($"❌ Ошибка в PublishContainerAsync: {ex.Message}");
			throw;
		}
	}

	private async Task<ContainerResult> CreateSingleMediaContainerAsync(
		string base64String,
		string caption,
		List<string> tempFilesTracker,
		string accessToken,
		string? locationId = null,
		bool isAiGenerated = false)
	{
		try
		{
			_logger.LogInformation("CreateSingleMediaContainerAsync - Start. LocationId: '{LocId}'", locationId);

			// Метку ИИ ставим ТОЛЬКО на видео (Reels). Для фото всегда чистим теги!
			bool isVideo = InstagramAspectRatioFixer.IsVideoInput(base64String);
			bool applyAiLabel = isAiGenerated && isVideo;
			bool stripMetadata = !applyAiLabel;

			var (mediaPayload, cleanTempPath) = InstagramAspectRatioFixer.PrepareImageForInstagram(
				base64String,
				_siteSettings.TempFolder,
				stripMetadata);

			if (!string.IsNullOrEmpty(cleanTempPath))
				tempFilesTracker.Add(cleanTempPath);

			var (mediaUrl, localPath) = await SaveMediaLocallyAsync(mediaPayload, stripMetadata);

			if (!File.Exists(mediaPayload))
			{
				tempFilesTracker.Add(localPath);
			}

			await Task.Delay(500);

			bool isReel = IsVideoPathOrUrl(mediaUrl);
			bool sendAiFlag = isAiGenerated && isReel;

			string BuildContainerUrl(string? locId)
			{
				string locParam = (!string.IsNullOrWhiteSpace(locId) && locId.All(char.IsDigit))
					? $"&location_id={locId}"
					: "";

				string aiParam = sendAiFlag ? "&is_ai_generated=true" : "";

				if (isReel)
				{
					return $"me/media?video_url={Uri.EscapeDataString(mediaUrl)}" +
						   $"&caption={Uri.EscapeDataString(caption ?? "")}" +
						   "&media_type=REELS" +
						   "&share_to_feed=true" +
						   locParam +
						   aiParam +
						   $"&access_token={accessToken}";
				}
				else
				{
					return $"me/media?image_url={Uri.EscapeDataString(mediaUrl)}" +
						   $"&caption={Uri.EscapeDataString(caption ?? "")}" +
						   locParam +
						   $"&access_token={accessToken}";
				}
			}

			string containerUrl = BuildContainerUrl(locationId);
			var response = await _httpClient.PostAsync(containerUrl, null);
			var json = await response.Content.ReadAsStringAsync();

			// СТРАХОВКА: Если Meta пожаловалась именно на location_id (ошибка 100) — повторяем БЕЗ геометки!
			if (!response.IsSuccessStatusCode && json.Contains("location_id"))
			{
				_logger.LogWarning("[Instagram] Геолокация '{LocId}' не принята Meta. Повторная отправка поста БЕЗ геометки...", locationId);
				containerUrl = BuildContainerUrl(null);
				response = await _httpClient.PostAsync(containerUrl, null);
				json = await response.Content.ReadAsStringAsync();
			}

			if (!response.IsSuccessStatusCode)
			{
				throw new HttpRequestException($"Ошибка создания контейнера: {json}");
			}

			using var doc = JsonDocument.Parse(json);
			return new ContainerResult
			{
				Id = doc.RootElement.GetProperty("id").GetString(),
				ExternalContentUrl = mediaUrl
			};
		}
		catch (Exception ex)
		{
			_logger.LogError($"Ошибка в CreateSingleMediaContainerAsync: {ex.Message}");
			throw;
		}
	}

	private async Task<ContainerResult> CreateCarouselContainerAsync(List<string> base64Strings, string caption, List<string> tempFilesTracker, string accessToken, string? locationId = null,
		bool isAiGenerated = false)
	{
		try
		{
			bool stripMetadata = true; // Карусели всегда чистим, метку ИИ ставим только на Reels

			_logger.LogInformation("CreateCarouselContainerAsync - Start");
			var childrenIds = new List<string>();

			foreach (var base64String in base64Strings)
			{
				var (mediaPayload, cleanTempPath) = InstagramAspectRatioFixer.PrepareImageForInstagram(
					base64String,
					_siteSettings.TempFolder,
					stripMetadata);

				if (!string.IsNullOrEmpty(cleanTempPath))
					tempFilesTracker.Add(cleanTempPath);

				var (mediaUrl, localPath) = await SaveMediaLocallyAsync(mediaPayload, stripMetadata);

				if (!File.Exists(mediaPayload))
				{
					tempFilesTracker.Add(localPath);
				}

				bool isVideo = IsVideoPathOrUrl(mediaUrl);
				string childUrl = isVideo
					? $"me/media?video_url={Uri.EscapeDataString(mediaUrl)}&media_type=VIDEO&is_carousel_item=true&access_token={accessToken}"
					: $"me/media?image_url={Uri.EscapeDataString(mediaUrl)}&is_carousel_item=true&access_token={accessToken}";

				await Task.Delay(500);

				var childResponse = await _httpClient.PostAsync(childUrl, null);
				var childJson = await childResponse.Content.ReadAsStringAsync();

				if (!childResponse.IsSuccessStatusCode)
				{
					throw new Exception($"Не удалось создать дочерний контейнер: {childJson}");
				}

				using var childDoc = JsonDocument.Parse(childJson);
				var childId = childDoc.RootElement.GetProperty("id").GetString()!;
				childrenIds.Add(childId);

				if (isVideo)
				{
					bool isChildReady = await WaitForMediaReadyAsync(childId, accessToken, 120);
					if (!isChildReady) throw new Exception($"Видео {childId} не успело обработаться серверами Instagram.");
				}

				await Task.Delay(500);
			}

			var carouselUrl = $"me/media?access_token={accessToken}";
			var formData = new MultipartFormDataContent();
			formData.Add(new StringContent("CAROUSEL"), "media_type");
			formData.Add(new StringContent(caption ?? ""), "caption");

			//if (isAiGenerated)
			//{
			//	formData.Add(new StringContent("true"), "is_ai_generated");
			//}

			// Прикрепляем геолокацию ко всей карусели
			if (!string.IsNullOrEmpty(locationId))
			{
				formData.Add(new StringContent(locationId), "location_id");
			}

			for (int i = 0; i < childrenIds.Count; i++)
			{
				formData.Add(new StringContent(childrenIds[i]), $"children[{i}]");
			}

			var response = await _httpClient.PostAsync(carouselUrl, formData);
			var json = await response.Content.ReadAsStringAsync();

			if (!response.IsSuccessStatusCode)
			{
				throw new HttpRequestException($"Ошибка создания карусели: {json}");
			}

			using var doc = JsonDocument.Parse(json);
			return new ContainerResult { Id = doc.RootElement.GetProperty("id").GetString() };
		}
		catch (Exception ex)
		{
			_logger.LogError($"Ошибка в CreateCarouselContainerAsync: {ex.Message}");
			throw;
		}
	}

	private async Task<(string PublicUrl, string LocalPath)> SaveMediaLocallyAsync(string mediaInput, bool stripAiMetadata = true)
	{
		string tempFolder = _siteSettings.TempFolder;
		if (!Directory.Exists(tempFolder)) Directory.CreateDirectory(tempFolder);

		// =========================================================================
		// 1. ЕСЛИ ЭТО УЖЕ ЛОКАЛЬНЫЙ ФАЙЛ (пришел из нашего SocialPublicationFacade):
		// =========================================================================
		if (File.Exists(mediaInput))
		{
			string existingFileName = Path.GetFileName(mediaInput);

			if (stripAiMetadata && IsVideoPathOrUrl(mediaInput))
			{
				await VideoService.StripAiMetadataAsync(mediaInput, _logger);
			}

			string existingPublicUrl = $"{_siteSettings.AppUrl.TrimEnd('/')}/temp_media/{existingFileName}";
			return (existingPublicUrl, mediaInput);
		}

		// =========================================================================
		// 2. ЕСЛИ ЭТО BASE64 (старый сценарий для легких фото):
		// =========================================================================
		string extension = ".jpg";
		string cleanBase64 = mediaInput;

		if (mediaInput.Contains(","))
		{
			var parts = mediaInput.Split(',');
			var metaInfo = parts[0].ToLower();
			cleanBase64 = parts[1];

			if (metaInfo.Contains("video/mp4") || metaInfo.Contains("video/")) extension = ".mp4";
			else if (metaInfo.Contains("image/png")) extension = ".png";
		}

		string fileName = $"{Guid.NewGuid()}{extension}";
		string localPath = Path.Combine(tempFolder, fileName);

		byte[] fileBytes = Convert.FromBase64String(cleanBase64);
		await File.WriteAllBytesAsync(localPath, fileBytes);

		if (stripAiMetadata && extension == ".mp4")
		{
			await VideoService.StripAiMetadataAsync(localPath, _logger);
		}

		string publicUrl = $"{_siteSettings.AppUrl.TrimEnd('/')}/temp_media/{fileName}";
		return (publicUrl, localPath);
	}

	public async Task<string> PublishStoryFromBase64(string mediaInput, string accessToken)
	{
		if (string.IsNullOrEmpty(mediaInput))
		{
			_logger.LogWarning("❌ No media provided for story");
			return null;
		}

		CleanupOldTempFiles();

		string? localFilePathToDelete = null; // Удаляем файл ТОЛЬКО если мы сами создали его из Base64

		try
		{
			string mediaUrl;

			// =========================================================================
			// 1. ЕСЛИ ЭТО УЖЕ ЛОКАЛЬНЫЙ ФАЙЛ НА ДИСКЕ (пришел из фасада):
			// =========================================================================
			if (File.Exists(mediaInput))
			{
				string fileName = Path.GetFileName(mediaInput);
				mediaUrl = $"{_siteSettings.AppUrl.TrimEnd('/')}/temp_media/{fileName}";
				_logger.LogInformation("✅ [Instagram Story] Используем готовый локальный файл: {Path}", mediaInput);
			}
			else
			{
				// 2. ЕСЛИ ЭТО BASE64:
				string validBase64 = InstagramAspectRatioFixer.FixAspectRatioIfNeeded(mediaInput);
				var (mUrl, lPath) = await SaveMediaLocallyAsync(validBase64);
				mediaUrl = mUrl;
				localFilePathToDelete = lPath;
			}

			if (string.IsNullOrEmpty(mediaUrl))
			{
				_logger.LogError("❌ Не удалось получить ссылку на медиа для сторис");
				return null;
			}

			_logger.LogInformation("✅ Файл для сторис готов. Ссылка: {Url}", mediaUrl);

			string mediaType = mediaUrl.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "VIDEO" : "IMAGE";

			var media = new InstagramMedia
			{
				Media_Type = mediaType,
				Media_Url = mediaUrl,
			};

			var containerId = await CreateStoryContainer(media, accessToken);
			if (string.IsNullOrEmpty(containerId))
			{
				_logger.LogError("❌ Не удалось создать контейнер для сторис");
				return null;
			}

			var storyId = await WaitAndPublishContainer(containerId, accessToken);
			if (!string.IsNullOrEmpty(storyId))
			{
				_logger.LogInformation("✅ История Instagram успешно опубликована: {StoryId}", storyId);
				return storyId;
			}

			return null;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "❌ Ошибка публикации сторис в Instagram");
			return null;
		}
		finally
		{
			// Удаляем файл ТОЛЬКО если мы сами сгенерировали его из Base64.
			// Если файл пришел из фасада — фасад сам удалит его в конце!
			if (!string.IsNullOrEmpty(localFilePathToDelete) && File.Exists(localFilePathToDelete))
			{
				try { File.Delete(localFilePathToDelete); } catch { }
			}
		}
	}

	/// <summary>
	/// Получает список последних медиа-постов пользователя из Instagram (фото и видео)
	/// </summary>
	public async Task<List<InstagramMedia>> GetUserMediaAsync(string accessToken, int limit = 50)
	{
		var result = new List<InstagramMedia>();
		string url = $"https://graph.instagram.com/v21.0/me/media?fields=id,caption,media_type,media_url,timestamp&access_token={accessToken}&limit={limit}";

		try
		{
			var response = await _httpClient.GetAsync(url);
			if (!response.IsSuccessStatusCode)
			{
				var err = await response.Content.ReadAsStringAsync();
				_logger.LogError("[Instagram Media] Ошибка получения постов пользователя: {Err}", err);
				return result;
			}

			var json = await response.Content.ReadAsStringAsync();
			using var doc = JsonDocument.Parse(json);

			if (doc.RootElement.TryGetProperty("data", out var dataElement))
			{
				foreach (var item in dataElement.EnumerateArray())
				{
					var mediaType = item.TryGetProperty("media_type", out var mt) ? mt.GetString() : null;
					var mediaUrl = item.TryGetProperty("media_url", out var mu) ? mu.GetString() : null;
					var id = item.TryGetProperty("id", out var i) ? i.GetString() : null;

					// Нам подходят только те элементы, у которых есть прямая ссылка media_url (IMAGE или VIDEO)
					if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(mediaUrl) && (mediaType == "IMAGE" || mediaType == "VIDEO"))
					{
						result.Add(new InstagramMedia
						{
							Id = id,
							Media_Type = mediaType,
							Media_Url = mediaUrl,
							Caption = item.TryGetProperty("caption", out var c) ? c.GetString() : null
						});
					}
				}
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "[Instagram Media] Исключение при получении медиа профиля");
		}

		return result;
	}

	/// <summary>
	/// Выбирает случайный пост профиля (фото или видео), проксирует через наш сервер и публикует в Stories
	/// </summary>
	public async Task<DailyStoryResult> PublishDailyStoryAsync(InstagramDailyStoryDto dto)
	{
		if (string.IsNullOrEmpty(dto.AccessToken))
			return new DailyStoryResult { Success = false };

		var tempFilesTracker = new List<string>();

		try
		{
			_logger.LogInformation("[Daily Story] Запуск публикации ежедневной истории для @{User}...", dto.Username);

			// 1. Получаем посты аккаунта (и фото, и видео)
			var mediaList = await GetUserMediaAsync(dto.AccessToken, limit: 100);
			if (mediaList == null || !mediaList.Any())
			{
				_logger.LogWarning("[Daily Story] В профиле @{User} не найдено подходящих медиа для сторис.", dto.Username);
				return new DailyStoryResult { Success = false };
			}

			// 2. Достаем список уже использованных ID
			var usedIds = new HashSet<string>();
			try
			{
				if (!string.IsNullOrEmpty(dto.UsedMediaIdsJson))
				{
					usedIds = JsonSerializer.Deserialize<HashSet<string>>(dto.UsedMediaIdsJson) ?? new HashSet<string>();
				}
			}
			catch { usedIds = new HashSet<string>(); }

			// 3. Находим посты, которые еще НЕ публиковались в сторис
			var availableMedia = mediaList.Where(m => !usedIds.Contains(m.Id)).ToList();

			if (availableMedia.Count == 0)
			{
				_logger.LogInformation("[Daily Story] Все посты уже были в сторис. Сбрасываем цикл постов для @{User}.", dto.Username);
				usedIds.Clear();
				availableMedia = mediaList;
			}

			// 4. Выбираем случайный пост
			var random = new Random();
			var selectedMedia = availableMedia[random.Next(availableMedia.Count)];

			bool isVideo = selectedMedia.Media_Type == "VIDEO";
			string extension = isVideo ? ".mp4" : ".jpg";
			string tempFileName = $"{Guid.NewGuid()}{extension}";
			string tempLocalPath = System.IO.Path.Combine(_siteSettings.TempFolder, tempFileName);

			_logger.LogInformation("[Daily Story] Выбран пост для истории: ID {Id} ({Type}). Подготовка файла...",
				selectedMedia.Id, selectedMedia.Media_Type);

			// 5. СКАЧИВАЕМ ФАЙЛ С CDN INSTAGRAM НА НАШ СЕРВЕР (обход ограничения First-party ICG)
			using (var downloadClient = new HttpClient())
			{
				if (isVideo)
				{
					// Скачиваем видео потоком на диск
					using var response = await downloadClient.GetAsync(selectedMedia.Media_Url, HttpCompletionOption.ResponseHeadersRead);
					response.EnsureSuccessStatusCode();

					using var fs = new FileStream(tempLocalPath, FileMode.Create, FileAccess.Write, FileShare.None);
					await response.Content.CopyToAsync(fs);
					tempFilesTracker.Add(tempLocalPath);

					// ЕСЛИ ВКЛЮЧЕН ТЕКСТ-СТИКЕР ДЛЯ СТОРИС:
					if (dto.IsStoryOverlayTextEnabled && !string.IsNullOrWhiteSpace(dto.StoryOverlayText))
					{
						_logger.LogInformation("[Daily Story] Наложение стикера на видео сторис через FFmpeg...");

						// 1. Генерируем прозрачный PNG стикер
						var (badgeBytes, yRatio) = GenerateBadgePng(dto.StoryOverlayText, 1080f);

						if (badgeBytes.Length > 0)
						{
							// 2. Накладываем на видео и одновременно вырезаем метки ИИ
							await VideoService.OverlayBadgeOnVideoAsync(
								tempLocalPath, badgeBytes, yRatio, _logger);
						}
					}
					else
					{
						// Если оверлей выключен — просто очищаем C2PA метаданные ИИ
						await VideoService.StripAiMetadataAsync(tempLocalPath, _logger);
					}
				}
				else
				{
					// Фото скачиваем в байты
					var originalImageBytes = await downloadClient.GetByteArrayAsync(selectedMedia.Media_Url);

					// Если включен текст поверх сторис — накладываем наш стильный стикер
					if (dto.IsStoryOverlayTextEnabled && !string.IsNullOrWhiteSpace(dto.StoryOverlayText))
					{
						_logger.LogInformation("[Daily Story] Наложение текста-стикера на фото сторис...");
						originalImageBytes = OverlayTextOnImage(originalImageBytes, dto.StoryOverlayText.Trim());
					}

					await File.WriteAllBytesAsync(tempLocalPath, originalImageBytes);
					tempFilesTracker.Add(tempLocalPath);
				}
			}

			// Даем диску и веб-серверу 500 мс зафиксировать файл
			await Task.Delay(500);

			// Формируем нашу независимую публичную ссылку
			string localPublicUrl = $"{_siteSettings.AppUrl.TrimEnd('/')}/temp_media/{tempFileName}";

			var mediaToPublish = new InstagramMedia
			{
				Id = selectedMedia.Id,
				Media_Type = selectedMedia.Media_Type,
				Media_Url = localPublicUrl,
				Caption = selectedMedia.Caption
			};

			// 6. Создаем контейнер и публикуем в Stories через наш URL
			var containerId = await CreateStoryContainer(mediaToPublish, dto.AccessToken);
			if (string.IsNullOrEmpty(containerId))
			{
				_logger.LogError("[Daily Story] Не удалось создать контейнер истории для @{User}", dto.Username);
				return new DailyStoryResult { Success = false };
			}

			var storyId = await WaitAndPublishContainer(containerId, dto.AccessToken);
			if (!string.IsNullOrEmpty(storyId))
			{
				_logger.LogInformation("🌟 [Daily Story] Ежедневная история успешно опубликована! StoryId: {StoryId}", storyId);

				usedIds.Add(selectedMedia.Id);
				return new DailyStoryResult
				{
					Success = true,
					StoryId = storyId,
					NewUsedMediaIdsJson = JsonSerializer.Serialize(usedIds)
				};
			}

			return new DailyStoryResult { Success = false };
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "[Daily Story] Ошибка при публикации ежедневной сторис для @{User}", dto.Username);
			return new DailyStoryResult { Success = false };
		}
		finally
		{
			// Гарантированно удаляем временные файлы с сервера
			foreach (var path in tempFilesTracker)
			{
				try { if (File.Exists(path)) File.Delete(path); } catch { }
			}
		}
	}

	private async Task<string> CreateStoryContainer(InstagramMedia media, string accessToken)
	{
		string videoUrl = null;
		string imageUrl = null;

		if (media.Media_Type == "VIDEO")
		{
			videoUrl = media.Media_Url;
		}
		else
		{
			imageUrl = media.Media_Url;
		}

		var containerPayload = new
		{
			media_type = "STORIES",
			video_url = videoUrl, // Будет null, если это IMAGE
			image_url = imageUrl, // Будет null, если это VIDEO
			access_token = accessToken
		};

		var options = new JsonSerializerOptions
		{
			// КЛЮЧЕВОЕ ИСПРАВЛЕНИЕ: Не включать свойства со значением null
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
			PropertyNameCaseInsensitive = true
			// Примечание: Если вы используете Newtonsoft.Json, это JsonProperty.NullValueHandling = NullValueHandling.Ignore
		};

		var containerUrl = "https://graph.instagram.com/v19.0/me/media";

		var containerJson = JsonSerializer.Serialize(containerPayload, options);
		var containerContent = new StringContent(containerJson, Encoding.UTF8, "application/json");

		using var httpClient = new HttpClient();

		var containerResponse = await httpClient.PostAsync(containerUrl, containerContent);
		var containerResponseContent = await containerResponse.Content.ReadAsStringAsync();

		if (!containerResponse.IsSuccessStatusCode)
		{
			_logger.LogError($"❌ Failed to create story container: {containerResponseContent}");
			return null;
		}

		var containerData = JsonSerializer.Deserialize<Dictionary<string, string>>(containerResponseContent);
		return containerData?["id"];
	}

	private async Task<string> WaitAndPublishContainer(string containerId, string accessToken)
	{
		var maxAttempts = 30;
		var attempt = 0;

		while (attempt < maxAttempts)
		{
			await Task.Delay(3000);

			var statusUrl = $"https://graph.instagram.com/v19.0/{containerId}?fields=status,error_message&access_token={accessToken}";
			using var httpClient = new HttpClient();
			var statusResponse = await httpClient.GetAsync(statusUrl);
			var statusContent = await statusResponse.Content.ReadAsStringAsync();

			if (statusResponse.IsSuccessStatusCode)
			{
				var statusData = JsonSerializer.Deserialize<Dictionary<string, string>>(statusContent);
				var status = statusData?["status"] ?? "";

				_logger.LogInformation($"🔄 Container status: {status}");

				if (status == "FINISHED")
				{
					// Публикуем сторис
					var publishUrl = $"https://graph.instagram.com/v19.0/me/media_publish?creation_id={containerId}&access_token={accessToken}";

					_logger.LogInformation($"📤 Publishing story to: {publishUrl}");

					var publishResponse = await httpClient.PostAsync(publishUrl, null);
					var publishResponseContent = await publishResponse.Content.ReadAsStringAsync();

					if (publishResponse.IsSuccessStatusCode)
					{
						var publishData = JsonSerializer.Deserialize<StoryPublishResponse>(publishResponseContent);
						_logger.LogInformation($"✅ Story published successfully with ID: {publishData?.Id}");
						return publishData?.Id;
					}
					else
					{
						_logger.LogError($"❌ Failed to publish story: {publishResponseContent}");
						return null;
					}
				}
				else if (status == "ERROR" || status == "EXPIRED")
				{
					var errMsg = statusData?["error_message"] ?? "";
					_logger.LogError($"❌ Container failed with status: {status}, erroreMsg: {errMsg}");
					return null;
				}
			}

			attempt++;
			_logger.LogInformation($"⏳ Attempt {attempt}/{maxAttempts} - Container not ready yet");
		}

		_logger.LogError($"❌ Container not ready after {maxAttempts} attempts");
		return null;
	}

	/// <summary>
	/// Универсальная отправка медиафайла (фото, видео, голосовое) клиенту в Instagram Direct по URL
	/// </summary>
	public async Task<string?> SendMediaAttachmentAsync(string recipientId, string mediaType, string mediaUrl, string accessToken)
	{
		var url = $"{ApiVersion}/me/messages";

		// Нормализуем тип для Meta API: "image", "video", "audio"
		string cleanType = mediaType.ToLowerInvariant();
		if (cleanType == "photo") cleanType = "image";
		if (cleanType == "voice") cleanType = "audio";

		var payload = new
		{
			recipient = new { id = recipientId },
			message = new
			{
				attachment = new
				{
					type = cleanType,
					payload = new
					{
						url = mediaUrl,
						is_reusable = true
					}
				}
			}
		};

		using var request = new HttpRequestMessage(HttpMethod.Post, url);
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
		request.Content = JsonContent.Create(payload);

		var response = await _httpClient.SendAsync(request);
		var responseContent = await response.Content.ReadAsStringAsync();

		if (!response.IsSuccessStatusCode)
		{
			_logger.LogError("[Instagram Direct Media] ❌ Ошибка отправки ({Type}): {Err}", cleanType, responseContent);
			throw new Exception($"Instagram API Error: {responseContent}");
		}

		using var doc = JsonDocument.Parse(responseContent);
		string? messageId = doc.RootElement.TryGetProperty("message_id", out var mid) ? mid.GetString() : null;

		_logger.LogInformation("✅ [Instagram Direct Media] Файл ({Type}) успешно отправлен клиенту {RecipientId}!", cleanType, recipientId);
		return messageId;
	}

	/// <summary>
	/// Очистка старых файлов, которые могли остаться при экстренном падении сервера
	/// </summary>
	private void CleanupOldTempFiles()
	{
		try
		{
			string tempFolder = _siteSettings.TempFolder;

			if (Directory.Exists(tempFolder))
			{
				var oldFiles = Directory.GetFiles(tempFolder)
					.Select(f => new FileInfo(f))
					.Where(f => f.CreationTime < DateTimeNow.AddMinutes(-15)) // Удаляем все, что старше 15 минут
					.ToList();

				foreach (var file in oldFiles)
				{
					file.Delete();
					_logger.LogInformation($"[Очистка] Удален старый временный файл: {file.Name}");
				}
			}
		}
		catch (Exception ex)
		{
			_logger.LogError($"Ошибка при очистке старых файлов: {ex.Message}");
		}
	}

	private static bool IsVideoPathOrUrl(string value)
	{
		var ext = Path.GetExtension(value.Split('?')[0]).ToLowerInvariant();
		return ext is ".mp4" or ".mov" or ".m4v" or ".avi" or ".webm";
	}

	#region Models

	// Корневой ответ от поиска хештега
	public class HashtagSearchResponse
	{
		[JsonPropertyName("data")]
		public List<HashtagData> Data { get; set; }
	}

	// Объект с ID хештега
	public class HashtagData
	{
		[JsonPropertyName("id")]
		public string Id { get; set; }
	}

	public class InstaResponse
	{
		[JsonPropertyName("data")]
		public List<InstaMedia> Data { get; set; }
	}

	// Данные одного поста
	public class InstaMedia
	{
		[JsonPropertyName("id")]
		public string Id { get; set; }

		[JsonPropertyName("caption")]
		public string Caption { get; set; }

		[JsonPropertyName("media_type")]
		public string MediaType { get; set; } // IMAGE, VIDEO, CAROUSEL_ALBUM

		[JsonPropertyName("media_url")]
		public string MediaUrl { get; set; } // Ссылка на фото/видео

		[JsonPropertyName("permalink")]
		public string Permalink { get; set; } // Ссылка на пост в Instagram

		[JsonPropertyName("like_count")]
		public int LikeCount { get; set; }

		[JsonPropertyName("comments_count")]
		public int CommentsCount { get; set; }

		[JsonPropertyName("timestamp")]
		public string Timestamp { get; set; }

		// Для каруселей (альбомов)
		[JsonPropertyName("children")]
		public InstaChildren Children { get; set; }
	}

	// Обертка для вложений карусели
	public class InstaChildren
	{
		[JsonPropertyName("data")]
		public List<InstaChildMedia> Data { get; set; }
	}

	// Данные вложения (слайда)
	public class InstaChildMedia
	{
		[JsonPropertyName("id")]
		public string Id { get; set; }

		[JsonPropertyName("media_type")]
		public string MediaType { get; set; }

		[JsonPropertyName("media_url")]
		public string MediaUrl { get; set; }
	}

	public class ContainerResult
	{
		public string Id { get; set; }
		public string ExternalContentUrl { get; set; }
	}

	public class CreateMediaResult
	{
		public string Id { get; set; }
		public bool Success { get; set; }
		public string ErrorMessage { get; set; }
		public string ExternalContentUrl { get; set; }
	}

	public class InstagramMedia
	{
		public string Id { get; set; }
		public string Caption { get; set; }
		public string Media_Type { get; set; }
		public string Media_Url { get; set; }
		public string Permalink { get; set; }
		public string Thumbnail_Url { get; set; }
		public DateTime Timestamp { get; set; }
	}

	public class MediaResponse
	{
		[JsonPropertyName("data")]
		public List<InstagramMedia> Data { get; set; }

		[JsonPropertyName("paging")]
		public Paging Paging { get; set; }
	}

	public class Paging
	{
		[JsonPropertyName("cursors")]
		public Cursors Cursors { get; set; }
	}

	public class Cursors
	{
		[JsonPropertyName("before")]
		public string Before { get; set; }

		[JsonPropertyName("after")]
		public string After { get; set; }
	}

	public class StoryPublishResponse
	{
		[JsonPropertyName("id")]
		public string Id { get; set; }
	}

	////
	public class InstagramWebhookPayload
	{
		[JsonPropertyName("object")]
		public string Object { get; set; }

		[JsonPropertyName("entry")]
		public List<InstagramEntry> Entry { get; set; }
	}

	public class InstagramEntry
	{
		[JsonPropertyName("id")]
		public string Id { get; set; }

		[JsonPropertyName("time")]
		public long Time { get; set; }

		[JsonPropertyName("messaging")]
		public List<InstagramMessaging> Messaging { get; set; }

		[JsonPropertyName("changes")]
		public List<InstagramChange> Changes { get; set; }
	}

	public class InstagramMessaging
	{
		[JsonPropertyName("sender")]
		public InstagramUser Sender { get; set; }

		[JsonPropertyName("recipient")]
		public InstagramUser Recipient { get; set; }

		[JsonPropertyName("timestamp")]
		public long Timestamp { get; set; }

		[JsonPropertyName("message")]
		public InstagramMessage Message { get; set; }

		[JsonPropertyName("read")]
		public InstagramRead Read { get; set; }
	}

	public class InstagramRead
	{
		[JsonPropertyName("mid")]
		public string MessageId { get; set; }
	}

	public class InstagramMessage
	{
		[JsonPropertyName("mid")]
		public string MessageId { get; set; }

		[JsonPropertyName("text")]
		public string Text { get; set; }

		[JsonPropertyName("is_echo")]
		public bool IsEcho { get; set; }

		[JsonPropertyName("attachments")]
		public List<InstagramAttachment> Attachments { get; set; }
	}

	public class InstagramAttachment
	{
		[JsonPropertyName("type")]
		public string Type { get; set; } // "image", "video", etc.

		[JsonPropertyName("payload")]
		public InstagramAttachmentPayload Payload { get; set; }
	}

	public class InstagramAttachmentPayload
	{
		[JsonPropertyName("url")]
		public string Url { get; set; }
	}

	public class InstagramUser
	{
		[JsonPropertyName("id")]
		public string Id { get; set; }

		[JsonPropertyName("username")]
		public string Username { get; set; }

		[JsonPropertyName("self_ig_scoped_id")]
		public string SelfIgScopedId { get; set; } // Добавь это поле
	}

	public class InstagramChange
	{
		[JsonPropertyName("field")]
		public string Field { get; set; }

		[JsonPropertyName("value")]
		public JsonElement Value { get; set; } // Изменено на JsonElement для гибкости
	}

	// Модель для комментариев
	public class CommentValue
	{
		[JsonPropertyName("id")]
		public string Id { get; set; }

		[JsonPropertyName("text")]
		public string Text { get; set; }

		[JsonPropertyName("from")]
		public InstagramUser From { get; set; }

		[JsonPropertyName("media")]
		public InstagramMedia Media { get; set; }

		[JsonPropertyName("parent_id")]
		public string ParentId { get; set; }
	}
	#endregion
}
