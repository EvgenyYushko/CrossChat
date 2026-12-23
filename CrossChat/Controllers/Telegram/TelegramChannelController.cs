using System.Security.Claims;
using CrossChat.Data;
using CrossChat.Data.Entities;
using CrossChat.Integrations.Enums;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Interfaces.Google;
using CrossChat.Integrations.Models;
using CrossChat.Integrations.Models.Site;
using CrossChat.Integrations.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Telegram.Bot;
using static CrossChat.Infrastructure.Constants.EnvConstants;

namespace CrossChat.Controllers
{
	[Authorize]
	[Route("telegram-channel")]
	public class TelegramChannelController : BaseController // <-- Наследуемся от BaseController
	{
		private readonly AppDbContext _db;
		private readonly IDistributedCache _cache;
		private readonly ILogger<TelegramChannelController> _logger;
		private readonly ITelegramBotClient _botClient;
		private readonly ITelegramService _telegramService;
		private readonly IGoogleDriveUploader _googleDriveUploader;
		private readonly SiteSettings _siteSettings;

		public TelegramChannelController(
			AppDbContext db,
			IDistributedCache cache,
			ILogger<TelegramChannelController> logger,
			ITelegramBotClient botClient,
			ITelegramService telegramService,
			IGoogleDriveUploader googleDriveUploader,
			SiteSettings siteSettings
			) // <-- ДОБАВЛЕНО
		{
			_db = db;
			_cache = cache;
			_logger = logger;
			_botClient = botClient;
			_telegramService = telegramService;
			_googleDriveUploader = googleDriveUploader;
			_siteSettings = siteSettings;
		}

		// ==========================================================
		// 1. СТРАНИЦА НАСТРОЕК КАНАЛА (/telegram-channel)
		// ==========================================================
		[HttpGet]
		public async Task<IActionResult> Index(int? botId)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var user = await _db.Users.FindAsync(userId);
			ViewBag.IsTgLinked = user?.TelegramUserId.HasValue ?? false;

			TelegramChannelSettings? settings = null;
			if (botId.HasValue)
			{
				settings = await _db.TelegramChannelSettings
					.FirstOrDefaultAsync(s => s.Id == botId && s.UserId == userId);

				// МЕТОД BaseController: считаем посты для предупреждения перед отключением
				ViewBag.LinkedPostsCount = await GetLinkedPostsCountAsync(NetworkType.TelegramChannel, botId.Value);
			}
			else
			{
				ViewBag.LinkedPostsCount = 0;
			}

			ViewBag.Profiles = await _db.Profile.Where(p => p.UserId == userId).ToListAsync();

			return View(settings);
		}

		// ==========================================================
		// 2. ГЕНЕРАЦИЯ ДИПЛИНКА ДЛЯ ПРИВЯЗКИ TELEGRAM
		// ==========================================================
		[HttpPost("generate-link-code")]
		public async Task<IActionResult> GenerateLinkCode()
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var code = Guid.NewGuid().ToString("N")[..8];

			await _cache.SetStringAsync($"tg_link:{code}", userId.ToString(), new DistributedCacheEntryOptions
			{
				AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15)
			});

			var deepLink = $"https://t.me/Croshub_bot?start=link_{code}";
			return Json(new { link = deepLink });
		}

		// ==========================================================
		// 3. СОХРАНЕНИЕ НАСТРОЕК КАНАЛА
		// ==========================================================
		[HttpPost("update")]
		[Authorize]
		public async Task<IActionResult> Update(
			int botId,
			int profileId,
			bool autoApproveJoinRequests,
			bool notifyOnJoinRequests,
			bool notifyOnMemberLeft,
			bool autoReactToMessages = false,
			string? allowedReactions = null,
			bool deleteServiceMessages = false,
			bool isDirectMessagesEnabled = false,
			string? directMessagesPrompt = null,
			string? directMessagesPromptStage2 = null,
			int directMessagesStage2After = 10,
			string? directMessagesPromptStage3 = null,
			int directMessagesStage3After = 20,
			int maxAnswerMessagesCount = 100,
			string? dailyLimitPrompt = null,
			bool isAutoMediaEnabled = false,
			bool processPhotos = false,
			bool processVideos = false,
			bool processAudios = false
		)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var channel = await _db.TelegramChannelSettings
				.FirstOrDefaultAsync(c => c.Id == botId && c.UserId == userId);

			if (channel != null)
			{
				var isActiveRaw = Request.Form["isActive"].ToString();
				channel.IsActive = isActiveRaw.Contains("true");
				channel.ProfileId = profileId;

				channel.AutoApproveJoinRequests = autoApproveJoinRequests;
				channel.NotifyOnJoinRequests = notifyOnJoinRequests;
				channel.NotifyOnMemberLeft = notifyOnMemberLeft;
				channel.DeleteServiceMessages = deleteServiceMessages;

				channel.AutoReactToMessages = autoReactToMessages;
				channel.AllowedReactions = string.IsNullOrWhiteSpace(allowedReactions) ? "👍" : allowedReactions.Trim();

				if (!channel.IsGroup)
				{
					channel.IsDirectMessagesEnabled = isDirectMessagesEnabled;
					if (directMessagesPrompt != null)
						channel.DirectMessagesPrompt = directMessagesPrompt;

					channel.DirectMessagesPromptStage2 = string.IsNullOrWhiteSpace(directMessagesPromptStage2) ? null : directMessagesPromptStage2.Trim();
					channel.DirectMessagesStage2After = directMessagesStage2After > 0 ? directMessagesStage2After : 10;

					channel.DirectMessagesPromptStage3 = string.IsNullOrWhiteSpace(directMessagesPromptStage3) ? null : directMessagesPromptStage3.Trim();
					channel.DirectMessagesStage3After = directMessagesStage3After > 0 ? directMessagesStage3After : 20;

					channel.MaxAnswerMessagesCount = maxAnswerMessagesCount >= 0 ? maxAnswerMessagesCount : 100;
					channel.DailyLimitPrompt = string.IsNullOrWhiteSpace(dailyLimitPrompt) ? null : dailyLimitPrompt.Trim();

					channel.IsAutoMediaEnabled = isAutoMediaEnabled;
					channel.ProcessPhotos = processPhotos;
					channel.ProcessVideos = processVideos;
					channel.ProcessAudios = processAudios;
				}

				await _db.SaveChangesAsync();
				_logger.LogInformation("✅ [Telegram] Настройки '{Title}' обновлены.", channel.ChannelTitle);
			}

			return RedirectToAction("Index", new { botId = botId, saved = "true" });
		}

		// ==========================================================
		// 4. ОТКЛЮЧЕНИЕ КАНАЛА (С УМНОЙ ОЧИСТКОЙ ПОСТОВ ИЗ BaseController)
		// ==========================================================
		[HttpPost("disconnect")]
		[Authorize]
		public async Task<IActionResult> Disconnect([FromForm] int botId)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
			var settings = await _db.TelegramChannelSettings
				.FirstOrDefaultAsync(s => s.Id == botId && s.UserId == userId);

			if (settings != null)
			{
				// 1. Умная очистка публикаций и файлов Google Drive:
				if (!settings.IsGroup)
					await CleanupLinkedPostsAsync(NetworkType.TelegramChannel, botId);

				// 2. Бот вежливо выходит из канала в самом Telegram (если может)
				try
				{
					await _botClient.LeaveChat(settings.ChannelId);
				}
				catch (Exception ex)
				{
					_logger.LogWarning(ex, "Не удалось выполнить LeaveChat для канала {ChannelId}", settings.ChannelId);
				}

				var galleryDriveIds = await _db.TelegramChannelMediaItems
					.AsNoTracking()
					.Where(m => m.TelegramChannelSettingsId == settings.Id)
					.Select(m => m.GoogleDriveFileId)
					.ToListAsync();

				foreach (var driveId in galleryDriveIds)
				{
					try { await _googleDriveUploader.DeleteFileByIdAsync(driveId); } catch { }
				}

				// 3. Удаляем канал из БД
				_db.TelegramChannelSettings.Remove(settings);
				await _db.SaveChangesAsync();

				if (!settings.IsGroup)
				{
					await CleanupLinkedPostsAsync(NetworkType.TelegramChannel, botId);
					await CleanupLinkedInboxAsync(NetworkType.TelegramChannel, botId);
				}

				_logger.LogInformation("✅ [Telegram Channel] Канал '{Title}' успешно отключен с сайта.", settings.ChannelTitle);
			}

			return RedirectToAction("Profile", "Auth");
		}

		// ==========================================================
		// СТРАНИЦА АНАЛИТИКИ TELEGRAM КАНАЛА (/telegram-channel/analytics)
		// ==========================================================
		[HttpGet("analytics")]
		public async Task<IActionResult> Analytics(int botId)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			// Проверяем принадлежность канала пользователю
			var channel = await _db.TelegramChannelSettings
				.Include(c => c.Profile)
				.FirstOrDefaultAsync(c => c.Id == botId && c.UserId == userId);

			if (channel == null) return RedirectToAction("Index");

			// 1. ВСЕГДА получаем живое число подписчиков прямо из Telegram Bot API!
			int liveSubscribers = await _telegramService.GetChatMemberCountAsync(channel.ChannelId);

			var model = new TelegramChannelAnalyticsPageDto
			{
				Stats = new TelegramChannelStatsDto
				{
					ChannelId = channel.ChannelId,
					ChannelTitle = channel.ChannelTitle,
					ChannelUsername = channel.ChannelUsername,
					ProfilePictureUrl = channel.ProfilePictureUrl,
					SubscribersCount = liveSubscribers,
					AutoApproveJoinRequests = channel.AutoApproveJoinRequests
				}
			};

			// 2. ЕСЛИ КАНАЛ ПУБЛИЧНЫЙ — ПАРСИМ РЕАЛЬНЫЕ ПОСТЫ, ПРОСМОТРЫ И РЕАКЦИИ
			if (!channel.IsGroup && !string.IsNullOrEmpty(channel.ChannelUsername))
			{
				var posts = await _telegramService.GetPublicChannelPostsAsync(channel.ChannelUsername, liveSubscribers);
				model.Posts = posts;

				if (posts.Any())
				{
					model.Stats.TotalViewsOnFeed = posts.Sum(p => p.Views);
					model.Stats.TotalReactionsOnFeed = posts.Sum(p => p.Reactions);

					var validEr = posts.Where(p => p.EngagementRate > 0).ToList();
					model.Stats.AverageEr = validEr.Any() ? Math.Round(validEr.Average(p => p.EngagementRate), 1) : 0;
				}
			}

			ViewBag.BotId = botId;
			return View(model);
		}

		// ==========================================================
		// 🖼️ МЕДИАТЕКА TELEGRAM КАНАЛА
		// ==========================================================
		[HttpGet("media-gallery")]
		public async Task<IActionResult> MediaGallery(int botId)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var settings = await _db.TelegramChannelSettings
				.FirstOrDefaultAsync(s => s.Id == botId && s.UserId == userId && !s.IsGroup);

			if (settings == null) return NotFound();

			bool hasDefault = await _db.TelegramChannelMediaCategories
				.AnyAsync(c => c.TelegramChannelSettingsId == botId && c.IsDefault);

			if (!hasDefault)
			{
				_db.TelegramChannelMediaCategories.Add(new TelegramChannelMediaCategory
				{
					TelegramChannelSettingsId = botId,
					Name = "Общее",
					Description = "Общие фото и видео, селфи, лайфстайл",
					IsDefault = true
				});
				await _db.SaveChangesAsync();
			}

			var categories = await _db.TelegramChannelMediaCategories
				.AsNoTracking()
				.Where(c => c.TelegramChannelSettingsId == botId)
				.Include(c => c.Items)
					.ThenInclude(i => i.SentHistory)
				.OrderByDescending(c => c.IsDefault)
				.ThenBy(c => c.CreatedAtUtc)
				.ToListAsync();

			ViewBag.Categories = categories;
			return View("MediaGallery", settings);
		}

		[HttpPost("media-gallery/toggle-auto")]
		public async Task<IActionResult> ToggleAutoMedia([FromBody] TgToggleAutoMediaDto dto)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
			var settings = await _db.TelegramChannelSettings
				.FirstOrDefaultAsync(s => s.Id == dto.BotId && s.UserId == userId);

			if (settings == null) return Unauthorized();

			settings.IsAutoMediaEnabled = dto.Enabled;
			await _db.SaveChangesAsync();

			return Ok(new { success = true, enabled = settings.IsAutoMediaEnabled });
		}

		[HttpPost("media-gallery/categories/create")]
		public async Task<IActionResult> CreateMediaCategory([FromBody] TgCreateMediaCategoryDto dto)
		{
			if (string.IsNullOrWhiteSpace(dto.Name))
				return BadRequest(new { success = false, error = "Введите название категории" });

			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
			bool isOwner = await _db.TelegramChannelSettings.AnyAsync(s => s.Id == dto.BotId && s.UserId == userId);
			if (!isOwner) return Unauthorized();

			var category = new TelegramChannelMediaCategory
			{
				TelegramChannelSettingsId = dto.BotId,
				Name = dto.Name.Trim(),
				Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim(),
				IsDefault = false
			};

			_db.TelegramChannelMediaCategories.Add(category);
			await _db.SaveChangesAsync();

			return Ok(new { success = true, id = category.Id });
		}

		[HttpPost("media-gallery/categories/delete")]
		public async Task<IActionResult> DeleteMediaCategory([FromBody] TgDeleteMediaCategoryDto dto)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var category = await _db.TelegramChannelMediaCategories
				.Include(c => c.TelegramChannelSettings)
				.Include(c => c.Items)
				.FirstOrDefaultAsync(c => c.Id == dto.CategoryId && c.TelegramChannelSettings.UserId == userId);

			if (category == null) return NotFound();
			if (category.IsDefault) return BadRequest(new { success = false, error = "Дефолтную категорию нельзя удалить." });

			foreach (var item in category.Items)
			{
				try { await _googleDriveUploader.DeleteFileByIdAsync(item.GoogleDriveFileId); } catch { }
			}

			_db.TelegramChannelMediaCategories.Remove(category);
			await _db.SaveChangesAsync();

			return Ok(new { success = true });
		}

		[HttpPost("media-gallery/upload")]
		[RequestSizeLimit(100 * 1024 * 1024)]
		public async Task<IActionResult> UploadGalleryMedia(
			[FromForm] int botId,
			[FromForm] int categoryId,
			[FromForm] List<IFormFile> files)
		{
			if (files == null || files.Count == 0)
				return BadRequest(new { success = false, error = "Файлы не выбраны." });

			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var category = await _db.TelegramChannelMediaCategories
				.Include(c => c.TelegramChannelSettings)
				.FirstOrDefaultAsync(c => c.Id == categoryId &&
											c.TelegramChannelSettingsId == botId &&
											c.TelegramChannelSettings.UserId == userId);

			if (category == null) return NotFound(new { success = false, error = "Категория не найдена." });

			if (!Directory.Exists(_siteSettings.TempFolder))
				Directory.CreateDirectory(_siteSettings.TempFolder);

			int uploadedCount = 0;
			var errors = new List<string>();

			foreach (var file in files)
			{
				if (file.Length == 0) continue;

				var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
				bool isVideo = ext is ".mp4" or ".mov";
				bool isImage = ext is ".jpg" or ".jpeg" or ".png" or ".webp";

				if (!isVideo && !isImage)
				{
					errors.Add($"{file.FileName}: неподдерживаемый формат (разрешены jpg, png, webp, mp4, mov).");
					continue;
				}

				string tempPath = Path.Combine(_siteSettings.TempFolder, $"tg_gal_up_{Guid.NewGuid():N}{ext}");
				try
				{
					using (var fs = new FileStream(tempPath, FileMode.Create))
					{
						await file.CopyToAsync(fs);
					}

					if (isVideo)
					{
						tempPath = await VideoService.CompressVideoForDirectAsync(tempPath, _logger);
						await VideoService.StripAiMetadataAsync(tempPath, _logger);
					}

					string? thumbBase64 = await VideoService.CreateGalleryThumbnailBase64Async(tempPath, isVideo);
					long finalSize = new FileInfo(tempPath).Length;
					string mimeType = isVideo ? "video/mp4" : (ext == ".png" ? "image/png" : "image/jpeg");
					string driveFileName = $"tg_ch_{botId}_cat_{categoryId}_{Guid.NewGuid():N}{(isVideo ? ".mp4" : ext)}";

					string driveFileId;
					using (var uploadStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read))
					{
						driveFileId = await _googleDriveUploader.UploadStreamAsync(
							uploadStream,
							driveFileName,
							GOOGLE_POSTS_FOLDER_ID,
							mimeType);
					}

					_db.TelegramChannelMediaItems.Add(new TelegramChannelMediaItem
					{
						TelegramChannelSettingsId = botId,
						CategoryId = categoryId,
						MediaType = isVideo ? "video" : "image",
						GoogleDriveFileId = driveFileId,
						FileName = Path.GetFileName(file.FileName),
						MimeType = mimeType,
						FileSizeBytes = finalSize,
						ThumbnailBase64 = thumbBase64
					});

					await _db.SaveChangesAsync();
					uploadedCount++;
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "[TG Media Gallery] Ошибка загрузки файла {Name}", file.FileName);
					errors.Add($"{file.FileName}: {ex.Message}");
				}
				finally
				{
					if (System.IO.File.Exists(tempPath))
					{
						try { System.IO.File.Delete(tempPath); } catch { }
					}
				}
			}

			return Ok(new { success = uploadedCount > 0, uploadedCount, errors });
		}

		[HttpPost("media-gallery/items/delete")]
		public async Task<IActionResult> DeleteGalleryItem([FromBody] TgDeleteGalleryItemDto dto)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var item = await _db.TelegramChannelMediaItems
				.Include(i => i.Category)
					.ThenInclude(c => c.TelegramChannelSettings)
				.FirstOrDefaultAsync(i => i.Id == dto.ItemId && i.Category.TelegramChannelSettings.UserId == userId);

			if (item == null) return NotFound();

			try { await _googleDriveUploader.DeleteFileByIdAsync(item.GoogleDriveFileId); } catch { }

			_db.TelegramChannelMediaItems.Remove(item);
			await _db.SaveChangesAsync();

			return Ok(new { success = true });
		}

		public class TgToggleAutoMediaDto { public int BotId { get; set; } public bool Enabled { get; set; } }
		public class TgCreateMediaCategoryDto { public int BotId { get; set; } public string Name { get; set; } = string.Empty; public string? Description { get; set; } }
		public class TgDeleteMediaCategoryDto { public int CategoryId { get; set; } }
		public class TgDeleteGalleryItemDto { public int ItemId { get; set; } }
	}
}