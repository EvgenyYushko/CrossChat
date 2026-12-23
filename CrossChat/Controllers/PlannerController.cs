using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrossChat.Data;
using CrossChat.Data.Emuns;
using CrossChat.Data.Entities;
using CrossChat.Data.Entities.Posting;
using CrossChat.Hubs;
using CrossChat.Integrations.Enums;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Interfaces.Google;
using CrossChat.Integrations.Models;
using CrossChat.Integrations.Models.Posting;
using CrossChat.Integrations.Services;
using CrossChat.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Quartz;
using static CrossChat.Infrastructure.Constants.EnvConstants;
using static CrossChat.Worker.Helpers.TimeZoneHelper;

namespace CrossChat.Controllers
{
	[Authorize]
	[Route("planner")]
	public class PlannerController : Controller
	{
		// 1. Активные токены (когда Create уже выполняется):
		private static readonly ConcurrentDictionary<string, CancellationTokenSource> _uploadTokens = new();

		// 2. 🚀 ЧЕРНЫЙ СПИСОК (если отмена прилетела РАНЬШЕ, чем докачался файл):
		private static readonly ConcurrentDictionary<string, DateTime> _cancelledUploadIds = new();

		private readonly AppDbContext _db;
		private readonly IPostService _postService;
		private readonly IGoogleDriveUploader _googleDriveUploader;
		private readonly IHubContext<InboxHub> _hubContext; // <-- ВНЕДРЯЕМ ХАБ
		private readonly ILogger<PlannerController> _logger;
		private readonly IVoiceService _voiceService; // <-- ВНЕДРЯЕМ
		private readonly IAiService _aiService;                           // <-- ВНЕДРЯЕМ
		private readonly ISchedulerFactory _schedulerFactory;

		public PlannerController(
			AppDbContext db,
			IPostService postService,
			IGoogleDriveUploader googleDriveUploader,
			IHubContext<InboxHub> hubContext,
			ILogger<PlannerController> logger,
			IVoiceService voiceService,
			IAiService aiService,
			ISchedulerFactory schedulerFactory
			)
		{
			_db = db;
			_postService = postService;
			_googleDriveUploader = googleDriveUploader;
			_hubContext = hubContext;
			_logger = logger;
			_voiceService = voiceService;
			_aiService = aiService;
			_schedulerFactory = schedulerFactory;
		}

		[HttpGet]
		public async Task<IActionResult> Index(int profileId, string network, int? botId)
		{
			var profile = await _db.Profile
				.Include(p => p.InstagramSettingsList)
				.Include(p => p.FacebookSettingsList)
				.Include(p => p.ThreadsSettingsList)
				.Include(p => p.XSettingsList)
				.Include(p => p.TelegramUserBotSettingsList)
				.Include(p => p.TelegramSettings)
				.Include(p => p.TelegramChannelSettingsList)
				.Include(p => p.BlueSkySettingsList)
				.Include(p => p.YouTubeSettingsList)
				.FirstOrDefaultAsync(p => p.Id == profileId);

			if (profile == null) return NotFound();

			ViewBag.ProfileId = profileId;
			ViewBag.Network = network;
			ViewBag.BotId = botId;

			return View(profile);
		}

		// ==========================================================
		// 4. GET EVENTS (ДОБАВЛЯЕМ ЗНАЧОК 🔁 ДЛЯ ПОВТОРЯЮЩИХСЯ ПОСТОВ)
		// ==========================================================
		[HttpGet("events")]
		public async Task<IActionResult> GetEvents(int profileId, string networkType, int? botId)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			if (networkType == "All")
			{
				var posts = await _db.Posts
					.Include(p => p.NetworkStates)
					.Include(p => p.Media)
					.Where(p => p.ProfileId == profileId &&
								p.NetworkStates.Any(ns => ns.Status != (int)SocialStatus.None))
					.ToListAsync();

				var events = posts.Select(p =>
				{
					var activeStates = p.NetworkStates.Where(ns => ns.Status != (int)SocialStatus.None).ToList();
					var mainCaption = activeStates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Caption))?.Caption;
					if (string.IsNullOrWhiteSpace(mainCaption)) mainCaption = "Пост";

					// Если пост из серии повторений — добавляем красивый значок 🔁
					if (p.RecurrenceGroupId.HasValue)
					{
						mainCaption = "🔁 " + mainCaption;
					}

					string color = "#f59e0b"; // Оранжевый (Pending)
					if (activeStates.Any(ns => ns.Status == (int)SocialStatus.Error))
					{
						color = "#ef4444"; // Красный
					}
					else if (activeStates.All(ns => ns.Status == (int)SocialStatus.Published))
					{
						color = "#10b981"; // Зеленый
					}

					bool isPaid = activeStates.Any(ns => ns.IsPaid);
					int paidPrice = isPaid ? activeStates.Where(ns => ns.IsPaid).Max(ns => ns.Price) : 0;
					bool hasVideo = p.Media != null && p.Media.Any(m => m.MediaType == MediaType.Video);

					return new
					{
						id = p.Id,
						title = mainCaption,
						start = p.ShowDate.ToString("yyyy-MM-ddTHH:mm:ss"),
						backgroundColor = color,
						network = "All",
						isRecurring = p.RecurrenceGroupId.HasValue,
						isPaid = isPaid,
						paidPrice = paidPrice,
						hasVideo = hasVideo,
						activeNetworks = activeStates.Select(ns => $"{((NetworkType)ns.NetworkType).ToString()}_{ns.BotId}").ToList()
					};
				});

				return Json(events);
			}
			else
			{
				var netType = Enum.Parse<NetworkType>(networkType);
				int netTypeId = (int)netType;
				var finalBotId = botId ?? FindFirstActiveBotId(profileId, netType);

				var posts = await _db.Posts
					.Include(p => p.NetworkStates)
					.Include(p => p.Media)
					.Where(p => p.ProfileId == profileId &&
								p.NetworkStates.Any(ns => ns.NetworkType == netTypeId &&
														  ns.BotId == finalBotId &&
														  ns.Status != (int)SocialStatus.None))
					.ToListAsync();

				var events = posts.Select(p =>
				{
					var state = p.NetworkStates.FirstOrDefault(ns => ns.NetworkType == netTypeId && ns.BotId == finalBotId);
					var status = state?.Status ?? (int)SocialStatus.Pending;

					string color = status switch
					{
						(int)SocialStatus.Published => "#10b981",
						(int)SocialStatus.Error => "#ef4444",
						_ => "#f59e0b"
					};

					string title = string.IsNullOrWhiteSpace(state?.Caption) ? "Пост" : state.Caption;
					if (p.RecurrenceGroupId.HasValue)
					{
						title = "🔁 " + title;
					}

					bool isPaid = state?.IsPaid ?? false;
					int paidPrice = state?.Price ?? 0;
					bool hasVideo = p.Media != null && p.Media.Any(m => m.MediaType == MediaType.Video);

					return new
					{
						id = p.Id,
						title = title,
						start = p.ShowDate.ToString("yyyy-MM-ddTHH:mm:ss"),
						backgroundColor = color,
						network = networkType,
						isRecurring = p.RecurrenceGroupId.HasValue,
						isPaid = isPaid,
						paidPrice = paidPrice,
						hasVideo = hasVideo
					};
				});

				return Json(events);
			}
		}

		// ==========================================================
		// 1. СОЗДАНИЕ ПОСТА (С ПОДДЕРЖКОЙ СЕРИИ ПОВТОРЕНИЙ)
		// ==========================================================
		[HttpPost("create")]
		[RequestSizeLimit(300 * 1024 * 1024)]
		[RequestFormLimits(MultipartBodyLengthLimit = 300 * 1024 * 1024)]
		public async Task<IActionResult> Create(
			[FromForm] int profileId,
			[FromForm] string networkType,
			[FromForm] List<string> selectedNetworks,
			[FromForm] string? caption,
			[FromForm] DateTime showDate,
			[FromForm] int? botId,
			[FromForm] bool isRecurring,
			[FromForm] int recurrenceInterval,
			[FromForm] int recurrenceCount,
			[FromForm] string? uploadId,
			List<IFormFile> images,
			[FromForm] bool publishNow = false
			)
		{
			// 🚀 ПРОВЕРКА №1: Вдруг пользователь нажал отмену ЕЩЁ ДО того, как файл докачался на сервер?
			if (!string.IsNullOrEmpty(uploadId) && _cancelledUploadIds.ContainsKey(uploadId))
			{
				_logger.LogWarning("🛑 [Planner] Запрос {UploadId} был отменен клиентом еще ДО запуска! Прерываем без отправки в Google Drive.", uploadId);
				_cancelledUploadIds.TryRemove(uploadId, out _);
				return Ok(); // Мгновенно выходим!
			}

			using var cts = new CancellationTokenSource();
			if (!string.IsNullOrEmpty(uploadId))
			{
				_uploadTokens[uploadId] = cts;
				_logger.LogInformation("🔑 [Planner] Зарегистрирован ключ отмены: {UploadId}", uploadId);

				// Двойная страховка от микросекундной гонки:
				if (_cancelledUploadIds.ContainsKey(uploadId))
				{
					_logger.LogWarning("🛑 [Planner] Отмена прилетела во время регистрации {UploadId}! Прерываем.", uploadId);
					return Ok();
				}
			}

			try
			{
				var effectiveDate = publishNow ? DateTimeNow : showDate;
				var utcDate = DateTime.SpecifyKind(effectiveDate, DateTimeKind.Utc);
				var post = new BlogPost
				{
					Id = Guid.NewGuid(),
					ProfileId = profileId,
					CreatedAt = DateTimeNow,
					ShowDate = utcDate,
					Access = AccessLevel.Public
				};

				if (!FillNetworkData(post, networkType, selectedNetworks, caption, botId))
				{
					return BadRequest("Пожалуйста, выберите хотя бы одну социальную сеть для публикации.");
				}

				// Загрузка в Google Drive с контролем отмены
				await UploadMedia(images, post, cts.Token);

				if (isRecurring && recurrenceCount > 1)
				{
					int interval = recurrenceInterval > 0 ? recurrenceInterval : 7;
					int count = Math.Clamp(recurrenceCount, 1, 24); // максимум 24 цикла
					var groupId = Guid.NewGuid();

					post.RecurrenceGroupId = groupId;
					await _postService.AddPostAsync(post);

					// Генерируем последующие посты серии
					for (int i = 1; i < count; i++)
					{
						var repeatPost = new BlogPost
						{
							Id = Guid.NewGuid(),
							ProfileId = profileId,
							CreatedAt = DateTimeNow,
							ShowDate = utcDate.AddDays(interval * i),
							Access = AccessLevel.Public,
							RecurrenceGroupId = groupId,
							// Ссылаемся на те же самые файлы в Google Диске (без дублирования места!)
							Media = post.Media.Select(m => new PostMediaItem
							{
								MediaType = m.MediaType,
								GoogleDriveFileId = m.GoogleDriveFileId,
								ThumbnailDriveFileId = m.ThumbnailDriveFileId,
								FileName = m.FileName,
								MimeType = m.MimeType,
								FileSizeBytes = m.FileSizeBytes,
								SortOrder = m.SortOrder
							}).ToList()
						};

						// Копируем настройки соцсетей (текст, кнопки, геолокацию, звезды)
						foreach (var kvp in post.Networks)
						{
							repeatPost.Networks[kvp.Key] = new NetworkPostData
							{
								Status = kvp.Value.Status,
								Caption = kvp.Value.Caption,
								FirstComment = kvp.Value.FirstComment,
								IsPaid = kvp.Value.IsPaid,
								Price = kvp.Value.Price,
								IsVideoNote = kvp.Value.IsVideoNote,
								ButtonText = kvp.Value.ButtonText,
								ButtonUrl = kvp.Value.ButtonUrl,
								LocationId = kvp.Value.LocationId,
								LocationName = kvp.Value.LocationName,
								PrivacyStatus = kvp.Value.PrivacyStatus,
							};
						}

						await _postService.AddPostAsync(repeatPost);
					}

					_logger.LogInformation("[Planner] Создана серия из {Count} повторяющихся постов с шагом {Days} дн. GroupId: {GroupId}", count, interval, groupId);
				}
				else
				{
					await _postService.AddPostAsync(post);
				}

				if (publishNow)
				{
					await TriggerPostPublishingNowAsync();
				}

				return RedirectToAction("Index", "Planner", new { profileId, network = networkType, botId });
			}
			// 1. Клиент нажал отмену во время передачи на сервер (с телефона):
			catch (BadHttpRequestException)
			{
				_logger.LogWarning("⚠️ [Planner] Клиент оборвал соединение до завершения передачи файлов на сервер.");
				return Ok(); // Отвечаем 200, пост не создаем
			}
			// 2. Клиент нажал отмену во время передачи в Google Drive (с ПК):
			catch (OperationCanceledException)
			{
				_logger.LogWarning("🛑 [Planner] Отмена подтверждена. Загрузка в Google Drive остановлена, файлы удалены.");
				return Ok(); // Пост не создаем
			}
			finally
			{
				if (!string.IsNullOrEmpty(uploadId))
				{
					_uploadTokens.TryRemove(uploadId, out _);
					_cancelledUploadIds.TryRemove(uploadId, out _);
				}
			}
		}

		// ==========================================================
		// 2. ОБНОВЛЕНИЕ ПОСТА (ТОЛЬКО ЭТОТ ИЛИ ВСЯ СЕРИЯ)
		// ==========================================================
		[HttpPost("update/{id}")]
		[RequestSizeLimit(300 * 1024 * 1024)]
		[RequestFormLimits(MultipartBodyLengthLimit = 300 * 1024 * 1024)]
		public async Task<IActionResult> Update(
			Guid id,
			[FromForm] int profileId,
			[FromForm] string networkType,
			[FromForm] string? caption,
			[FromForm] DateTime showDate,
			[FromForm] int? botId,
			[FromForm] List<string> keptMediaDriveIds,
			[FromForm] List<string> selectedNetworks,
			// ФЛАГ: ПРИМЕНИТЬ КО ВСЕЙ СЕРИИ:
			[FromForm] bool updateSeries,
			[FromForm] string? uploadId,
			List<IFormFile> images,
			[FromForm] bool publishNow = false
			)
		{
			// 🚀 ПРОВЕРКА №1: Вдруг пользователь нажал отмену ЕЩЁ ДО того, как файл докачался на сервер?
			if (!string.IsNullOrEmpty(uploadId) && _cancelledUploadIds.ContainsKey(uploadId))
			{
				_logger.LogWarning("🛑 [Planner] Запрос {UploadId} был отменен клиентом еще ДО запуска! Прерываем без отправки в Google Drive.", uploadId);
				_cancelledUploadIds.TryRemove(uploadId, out _);
				return Ok(); // Мгновенно выходим!
			}

			// Создаем токен, который реагирует И на сигнал отмены, И на обрыв соединения
			using var cts = new CancellationTokenSource();
			if (!string.IsNullOrEmpty(uploadId))
			{
				_uploadTokens[uploadId] = cts;

				// Двойная страховка от микросекундной гонки:
				if (_cancelledUploadIds.ContainsKey(uploadId))
				{
					_logger.LogWarning("🛑 [Planner] Отмена прилетела во время регистрации {UploadId}! Прерываем.", uploadId);
					return Ok();
				}
			}

			try
			{
				var post = await _postService.GetPostByIdAsync(id);
				if (post == null) return NotFound();

				var effectiveDate = publishNow ? DateTimeNow : showDate;
				post.ShowDate = DateTime.SpecifyKind(effectiveDate, DateTimeKind.Utc);

				if (!FillNetworkData(post, networkType, selectedNetworks, caption, botId))
				{
					return BadRequest("Пожалуйста, выберите хотя бы одну социальную сеть.");
				}

				// Безопасное удаление убранных медиа
				var keptSet = keptMediaDriveIds != null ? new HashSet<string>(keptMediaDriveIds) : new HashSet<string>();
				var removedMedia = post.Media.Where(m => !keptSet.Contains(m.GoogleDriveFileId)).ToList();

				foreach (var media in removedMedia)
				{
					await SafeDeleteMediaFileAsync(media.GoogleDriveFileId, excludingPostId: post.Id);
					if (!string.IsNullOrEmpty(media.ThumbnailDriveFileId))
					{
						await SafeDeleteMediaFileAsync(media.ThumbnailDriveFileId, excludingPostId: post.Id);
					}
				}

				post.Media = post.Media.Where(m => keptSet.Contains(m.GoogleDriveFileId)).ToList();
				await UploadMedia(images, post, cts.Token);

				// Обновляем текущий пост
				await _postService.UpdatePostAsync(post);

				// ЕСЛИ ПОЛЬЗОВАТЕЛЬ ВЫБРАЛ: "ПРИМЕНИТЬ КО ВСЕЙ СЕРИИ"
				if (post.RecurrenceGroupId.HasValue && updateSeries)
				{
					var futurePosts = await _db.Posts
						.Include(p => p.Media)
						.Include(p => p.NetworkStates)
						.Where(p => p.RecurrenceGroupId == post.RecurrenceGroupId.Value &&
									p.Id != post.Id &&
									p.ShowDate >= post.ShowDate)
						.ToListAsync();

					foreach (var fPost in futurePosts)
					{
						// Обновляем медиафайлы (ссылаемся на актуальный набор)
						fPost.Media.Clear();
						foreach (var m in post.Media)
						{
							fPost.Media.Add(new PostMediaEntity
							{
								PostId = fPost.Id,
								MediaType = m.MediaType,
								GoogleDriveFileId = m.GoogleDriveFileId,
								ThumbnailDriveFileId = m.ThumbnailDriveFileId,
								FileName = m.FileName,
								MimeType = m.MimeType,
								FileSizeBytes = m.FileSizeBytes,
								SortOrder = m.SortOrder
							});
						}

						// Обновляем тексты, кнопки, звезды, локацию
						foreach (var state in fPost.NetworkStates)
						{
							string netKey = $"{((NetworkType)state.NetworkType).ToString()}_{state.BotId}";
							if (post.Networks.TryGetValue(netKey, out var netData))
							{
								state.Caption = netData.Caption;
								state.FirstComment = netData.FirstComment;
								state.IsPaid = netData.IsPaid;
								state.Price = netData.Price;
								state.IsVideoNote = netData.IsVideoNote;
								state.ButtonText = netData.ButtonText;
								state.ButtonUrl = netData.ButtonUrl;
								state.LocationId = netData.LocationId;
								state.LocationName = netData.LocationName;
							}
						}

						// 🚀 СБРАСЫВАЕМ СТАРЫЙ КЭШ ДЛЯ КАЖДОГО ПОСТА СЕРИИ:
						_postService.InvalidateCache(fPost.Id);
					}

					await _db.SaveChangesAsync();
					_logger.LogInformation("[Planner] Серия постов (GroupId: {GroupId}) успешно обновлена.", post.RecurrenceGroupId.Value);
				}

				if (publishNow)
				{
					await TriggerPostPublishingNowAsync();
				}

				return RedirectToAction("Index", "Planner", new { profileId, network = networkType, botId });
			}
			catch (BadHttpRequestException)
			{
				_logger.LogWarning("⚠️ [Planner] Клиент оборвал соединение до завершения передачи файлов на сервер.");
				return Ok();
			}
			catch (OperationCanceledException)
			{
				_logger.LogWarning("🛑 [Planner] Отмена подтверждена. Загрузка в Google Drive остановлена, файлы удалены.");
				return Ok();
			}
			finally
			{
				if (!string.IsNullOrEmpty(uploadId))
				{
					_uploadTokens.TryRemove(uploadId, out _);
					_cancelledUploadIds.TryRemove(uploadId, out _);
				}
			}
		}

		[HttpPost("cancel-upload")]
		[HttpGet("cancel-upload")]
		[IgnoreAntiforgeryToken]
		[AllowAnonymous]
		public IActionResult CancelUpload([FromQuery] string uploadId)
		{
			if (string.IsNullOrEmpty(uploadId)) return Ok();

			_logger.LogInformation(">>> [Cancel Signal Received] UploadId: {UploadId}", uploadId);

			// 1. СРАЗУ ВНОСИМ В ЧЕРНЫЙ СПИСОК (на случай, если Create еще принимает 15 МБ):
			_cancelledUploadIds[uploadId] = DateTime.UtcNow.AddMinutes(5);

			// 2. Если Create уже выполняется прямо сейчас — обрываем токен:
			if (_uploadTokens.TryGetValue(uploadId, out var cts))
			{
				_logger.LogWarning("🛑 [Planner] Активная передача в Google Drive остановлена для {UploadId}!", uploadId);
				try { cts.Cancel(); } catch { }
			}
			else
			{
				_logger.LogWarning("⏳ [Planner] Отмена зафиксирована ЗАРАНЕЕ для {UploadId} (сервер еще принимает файл).", uploadId);
			}

			return Ok(new { success = true });
		}

		private async Task UploadMedia(List<IFormFile> files, BlogPost post, CancellationToken cancellationToken = default)
		{
			if (files == null || files.Count == 0) return;

			int profileId = post.ProfileId;
			var uploadedDriveIds = new List<string>(); // Список для отката при отмене

			_logger.LogInformation("=== ЗАГРУЗКА МЕДИА В GOOGLE DRIVE ===");

			try
			{
				for (int i = 0; i < files.Count; i++)
				{
					// Проверяем: не нажал ли пользователь крестик прямо сейчас?
					cancellationToken.ThrowIfCancellationRequested();

					var file = files[i];
					if (file.Length == 0) continue;

					var isAudio = file.ContentType.StartsWith("audio/") ||
								  file.FileName.StartsWith("voice_") ||
								  file.FileName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
								  file.FileName.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ||
								  file.FileName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
								  file.FileName.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);

					var isVideo = !isAudio && (file.ContentType.StartsWith("video/") ||
								  file.FileName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
								  file.FileName.EndsWith(".mov", StringComparison.OrdinalIgnoreCase));

					var mediaType = isVideo ? MediaType.Video : (isAudio ? MediaType.Audio : MediaType.Image);

					string driveFileId;
					string? thumbDriveId = null;

					int lastPercent = -1;
					Action<long, long> reportDriveProgress = (sent, total) =>
					{
						if (total <= 0 || cancellationToken.IsCancellationRequested) return;
						int percent = (int)((sent * 100) / total);
						if (percent >= lastPercent + 5 || percent == 100)
						{
							lastPercent = percent;
							_hubContext.Clients.Group($"profile_inbox_{profileId}")
								.SendAsync("ServerUploadProgress", new
								{
									stage = "drive",
									fileName = file.FileName,
									percent = percent,
									text = $"☁️ Google Drive: {percent}%"
								});
						}
					};

					if (isVideo)
					{
						string tempVideoPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_{file.FileName}");

						try
						{
							using (var fs = new FileStream(tempVideoPath, FileMode.Create))
							{
								await file.CopyToAsync(fs, cancellationToken);
							}

							cancellationToken.ThrowIfCancellationRequested();

							using (var videoStream = new FileStream(tempVideoPath, FileMode.Open, FileAccess.Read))
							{
								driveFileId = await _googleDriveUploader.UploadStreamAsync(
									videoStream,
									file.FileName,
									GOOGLE_POSTS_FOLDER_ID,
									file.ContentType,
									reportDriveProgress,
									cancellationToken); // <-- ПЕРЕДАЕМ ТОКЕН В GOOGLE DRIVE!

								uploadedDriveIds.Add(driveFileId);
							}

							// Обложка видео
							string? thumbLocalPath = await VideoService.GenerateVideoThumbnailAsync(tempVideoPath);
							if (!string.IsNullOrEmpty(thumbLocalPath) && System.IO.File.Exists(thumbLocalPath))
							{
								try
								{
									using var thumbStream = new FileStream(thumbLocalPath, FileMode.Open, FileAccess.Read);
									string thumbName = $"thumb_{Path.GetFileNameWithoutExtension(file.FileName)}.jpg";

									thumbDriveId = await _googleDriveUploader.UploadStreamAsync(
										thumbStream,
										thumbName,
										GOOGLE_POSTS_FOLDER_ID,
										"image/jpeg",
										null,
										cancellationToken);

									if (!string.IsNullOrEmpty(thumbDriveId)) uploadedDriveIds.Add(thumbDriveId);
								}
								finally
								{
									try { System.IO.File.Delete(thumbLocalPath); } catch { }
								}
							}
						}
						finally
						{
							try { System.IO.File.Delete(tempVideoPath); } catch { }
						}
					}
					else
					{
						using var stream = file.OpenReadStream();
						driveFileId = await _googleDriveUploader.UploadStreamAsync(
							stream,
							file.FileName,
							GOOGLE_POSTS_FOLDER_ID,
							file.ContentType,
							reportDriveProgress,
							cancellationToken); // <-- ПЕРЕДАЕМ ТОКЕН В GOOGLE DRIVE!

						uploadedDriveIds.Add(driveFileId);
					}

					post.Media.Add(new PostMediaItem
					{
						MediaType = mediaType,
						GoogleDriveFileId = driveFileId,
						ThumbnailDriveFileId = thumbDriveId,
						FileName = file.FileName,
						MimeType = file.ContentType,
						FileSizeBytes = file.Length,
						SortOrder = post.Media.Count
					});

					_logger.LogInformation("Файл {FileName} сохранен. DriveId: {DriveId}", file.FileName, driveFileId);
				}
			}
			catch (OperationCanceledException)
			{
				// 🧹 ПОЛЬЗОВАТЕЛЬ НАЖАЛ «ОТМЕНА» ➔ ЧИСТИМ ВСЁ, ЧТО УСПЕЛО ЗАГРУЗИТЬСЯ!
				_logger.LogWarning("[Planner] Загрузка отменена пользователем! Удаляем сиротские файлы из Google Drive ({Count} шт)...", uploadedDriveIds.Count);

				foreach (var fileId in uploadedDriveIds)
				{
					try
					{
						await _googleDriveUploader.DeleteFileByIdAsync(fileId);
					}
					catch (Exception ex)
					{
						_logger.LogWarning(ex, "[Planner] Не удалось удалить временный файл {Id}", fileId);
					}
				}

				throw; // Пробрасываем отмену, чтобы пост не создался в базе данных
			}

			_logger.LogInformation("=========================================");
		}

		/// <summary>
		/// Эндпоинт для отображения превью фото и видео в календаре прямо из Google Drive
		/// </summary>
		[HttpGet("media/{driveFileId}")]
		public async Task<IActionResult> GetMediaFile(string driveFileId)
		{
			if (string.IsNullOrEmpty(driveFileId) || driveFileId == "undefined")
			{
				return BadRequest("Некорректный ID файла");
			}

			try
			{
				// Находим медиа в базе, чтобы отдать правильный MimeType (image/jpeg, video/mp4 и т.д.)
				var media = await _db.PostMedia.AsNoTracking().FirstOrDefaultAsync(m => m.GoogleDriveFileId == driveFileId);
				var contentType = !string.IsNullOrEmpty(media?.MimeType) ? media.MimeType : "image/jpeg";

				var stream = await _googleDriveUploader.GetFileStreamAsync(driveFileId);
				return File(stream, contentType, enableRangeProcessing: true);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Не удалось получить файл {DriveFileId} из Google Drive", driveFileId);
				return NotFound();
			}
		}

		/// <summary>
		/// Скачивание фото/видео из Планера с очисткой AI-метаданных (C2PA, EXIF, XMP) — точь-в-точь как при публикации
		/// </summary>
		[HttpGet("download-clean/{driveFileId}")]
		public async Task<IActionResult> DownloadCleanMedia(string driveFileId)
		{
			if (string.IsNullOrWhiteSpace(driveFileId) || driveFileId == "undefined")
				return BadRequest("Некорректный ID файла");

			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var media = await _db.PostMedia
				.Include(m => m.Post)
					.ThenInclude(p => p.Profile)
				.AsNoTracking()
				.FirstOrDefaultAsync(m => m.GoogleDriveFileId == driveFileId && m.Post.Profile.UserId == userId);

			if (media == null) return NotFound();

			string ext = Path.GetExtension(media.FileName);
			if (string.IsNullOrWhiteSpace(ext))
			{
				ext = media.MediaType == MediaType.Video ? ".mp4"
					: media.MediaType == MediaType.Audio ? ".ogg"
					: ".jpg";
			}

			string cleanName = string.IsNullOrWhiteSpace(media.FileName)
				? $"crosschat_clean_{DateTime.UtcNow:yyyyMMdd_HHmmss}{ext.ToLowerInvariant()}"
				: $"clean_{Path.GetFileName(media.FileName)}";

			string tempPath = Path.Combine(Path.GetTempPath(), $"dl_{Guid.NewGuid():N}{ext.ToLowerInvariant()}");

			try
			{
				// 1. Скачиваем оригинал из Google Drive на диск
				await _googleDriveUploader.DownloadFileAsync(driveFileId, tempPath);

				// 2. Прогоняем через ту же очистку от флагов ИИ, что и при публикации
				if (media.MediaType == MediaType.Video)
				{
					await VideoService.StripAiMetadataAsync(tempPath, _logger);

					string contentType = !string.IsNullOrWhiteSpace(media.MimeType) ? media.MimeType : "video/mp4";
					var stream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose);
					return File(stream, contentType, cleanName);
				}
				else if (media.MediaType == MediaType.Image)
				{
					byte[] cleanImageBytes = InstagramAspectRatioFixer.CleanAndPrepareImageBytes(tempPath);
					try { System.IO.File.Delete(tempPath); } catch { }

					string jpgName = Path.ChangeExtension(cleanName, ".jpg");
					return File(cleanImageBytes, "image/jpeg", jpgName);
				}
				else
				{
					string contentType = !string.IsNullOrWhiteSpace(media.MimeType) ? media.MimeType : "application/octet-stream";
					var stream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose);
					return File(stream, contentType, cleanName);
				}
			}
			catch (Exception ex)
			{
				if (System.IO.File.Exists(tempPath))
				{
					try { System.IO.File.Delete(tempPath); } catch { }
				}
				_logger.LogError(ex, "❌ [Planner Download] Не удалось подготовить чистый файл {DriveFileId}", driveFileId);
				return StatusCode(500, "Не удалось скачать файл");
			}
		}

		[HttpPost("update-date/{id}")]
		public async Task<IActionResult> UpdateDate(Guid id, [FromForm] DateTime newDate)
		{
			var post = await _postService.GetPostByIdAsync(id);
			if (post == null) return NotFound();

			var utcDate = DateTime.SpecifyKind(newDate, DateTimeKind.Utc);
			post.ShowDate = utcDate;

			// ЕСЛИ ПОСТ ПЕРЕНЕСЕН В БУДУЩЕЕ: Сбрасываем упавшие сети из Error обратно в Pending!
			if (utcDate > DateTimeNow)
			{
				foreach (var net in post.Networks.Values)
				{
					if (net.Status == SocialStatus.Error)
					{
						net.Status = SocialStatus.Pending;
					}
				}
			}

			await _postService.UpdatePostAsync(post);
			return Ok();
		}

		[HttpGet("get/{id}")]
		public async Task<IActionResult> GetPost(Guid id)
		{
			var post = await _postService.GetPostByIdAsync(id);
			var options = new JsonSerializerOptions
			{
				Converters = { new JsonStringEnumConverter() },
				Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
			};

			return post != null ? Json(post, options) : NotFound();
		}

		// ==========================================================
		// 3. УДАЛЕНИЕ ПОСТА (ТОЛЬКО ЭТОТ ИЛИ ВСЯ СЕРИЯ)
		// ==========================================================
		[HttpPost("delete/{id}")]
		public async Task<IActionResult> Delete(
			Guid id,
			[FromQuery] string networkType,
			[FromQuery] int? botId,
			[FromQuery] bool deleteSeries = false)
		{
			var post = await _postService.GetPostByIdAsync(id);
			if (post == null) return NotFound();

			// СЦЕНАРИЙ А: УДАЛЕНИЕ ВСЕЙ СЕРИИ
			if (post.RecurrenceGroupId.HasValue && deleteSeries)
			{
				var seriesPosts = await _db.Posts
					.Include(p => p.Media)
					.Where(p => p.RecurrenceGroupId == post.RecurrenceGroupId.Value && p.ShowDate >= post.ShowDate)
					.ToListAsync();

				var postIds = seriesPosts.Select(p => p.Id).ToList();

				// Удаляем медиафайлы только если они не используются другими постами вне этой серии
				var driveIds = seriesPosts.SelectMany(p => p.Media).Select(m => m.GoogleDriveFileId).Distinct().ToList();
				foreach (var dId in driveIds)
				{
					await SafeDeleteMediaFileAsync(dId, excludingPostIds: postIds);
				}

				foreach (var p in seriesPosts)
				{
					await _postService.DeletePostAsync(p.Id);
				}

				_logger.LogInformation("[Planner] Удалена вся серия постов (GroupId: {GroupId}) начиная с {Date}", post.RecurrenceGroupId.Value, post.ShowDate);
			}
			// СЦЕНАРИЙ Б: УДАЛЕНИЕ ТОЛЬКО ЭТОГО ПОСТА
			else
			{
				var activeNets = post.Networks.Where(n => n.Value.Status != SocialStatus.None).Select(n => n.Key).ToList();

				if (networkType == "All" || activeNets.Count <= 1)
				{
					// Безопасное удаление из Google Drive с защитой файлов серии
					foreach (var media in post.Media)
					{
						await SafeDeleteMediaFileAsync(media.GoogleDriveFileId, excludingPostId: post.Id);
						if (!string.IsNullOrEmpty(media.ThumbnailDriveFileId))
						{
							await SafeDeleteMediaFileAsync(media.ThumbnailDriveFileId, excludingPostId: post.Id);
						}
					}

					await _postService.DeletePostAsync(id);
				}
				else
				{
					var netType = Enum.Parse<NetworkType>(networkType);
					var finalBotId = botId ?? FindFirstActiveBotId(post.ProfileId, netType);
					var netKey = $"{networkType}_{finalBotId}";

					if (post.Networks.ContainsKey(netKey))
					{
						post.Networks[netKey] = new NetworkPostData { Status = SocialStatus.None, Caption = "" };
					}
					await _postService.UpdatePostAsync(post);
				}
			}

			return Ok();
		}


		// ==========================================================
		// ВСПОМОГАТЕЛЬНЫЙ МЕТОД: БЕЗОПАСНОЕ УДАЛЕНИЕ ИЗ GOOGLE DRIVE
		// (Удаляет файл из облака ТОЛЬКО если на него больше никто не ссылается!)
		// ==========================================================
		private async Task SafeDeleteMediaFileAsync(string? driveFileId, Guid? excludingPostId = null, List<Guid>? excludingPostIds = null)
		{
			if (string.IsNullOrEmpty(driveFileId)) return;

			try
			{
				var query = _db.PostMedia.AsNoTracking().Where(m => m.GoogleDriveFileId == driveFileId);

				if (excludingPostId.HasValue)
					query = query.Where(m => m.PostId != excludingPostId.Value);

				if (excludingPostIds != null && excludingPostIds.Any())
					query = query.Where(m => !excludingPostIds.Contains(m.PostId));

				bool isStillUsed = await query.AnyAsync();

				if (!isStillUsed)
				{
					await _googleDriveUploader.DeleteFileByIdAsync(driveFileId);
					_logger.LogInformation("[Storage] Файл {DriveId} удален из Google Drive (нет ссылок).", driveFileId);
				}
				else
				{
					_logger.LogInformation("[Storage] Файл {DriveId} сохранен в Google Drive (используется другими постами серии).", driveFileId);
				}
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "[Storage] Ошибка проверки использования файла {DriveId}", driveFileId);
			}
		}


		// ==========================================================
		// ПОИСК И АВТО-КЭШИРОВАНИЕ ГЕОЛОКАЦИЙ (META PLACES)
		// ==========================================================
		[HttpGet("locations/search")]
		public async Task<IActionResult> SearchLocations([FromQuery] string q)
		{
			// Проверяем / перезаполняем стартовый справочник
			if (!await _db.SavedLocations.AnyAsync())
			{
				var verifiedLocations = new List<SavedLocation>
				{
					// Проверенный в бою Нью-Йорк (Музей Гуггенхайма)
					new() { LocationId = "7640348500", Name = "Solomon R. Guggenheim Museum (New York, USA)" },
				};

				_db.SavedLocations.AddRange(verifiedLocations);
				await _db.SaveChangesAsync();
			}

			if (string.IsNullOrWhiteSpace(q))
			{
				var topList = await _db.SavedLocations
					.OrderByDescending(l => l.CreatedAt)
					.Take(12)
					.Select(l => new { id = l.LocationId, name = l.Name })
					.ToListAsync();
				return Json(topList);
			}

			string cleanQuery = q.Trim().ToLowerInvariant();

			var matches = await _db.SavedLocations
				.Where(l => l.Name.ToLower().Contains(cleanQuery))
				.OrderByDescending(l => l.CreatedAt)
				.Take(12)
				.Select(l => new { id = l.LocationId, name = l.Name })
				.ToListAsync();

			return Json(matches);
		}

		/// <summary>
		/// Добавление своего места вручную по ID Meta
		/// </summary>
		[HttpPost("locations/add-custom")]
		public async Task<IActionResult> AddCustomLocation([FromForm] string locationId, [FromForm] string name)
		{
			if (string.IsNullOrWhiteSpace(locationId) || string.IsNullOrWhiteSpace(name))
				return BadRequest("ID и название обязательны");

			locationId = locationId.Trim();
			name = name.Trim();

			if (!await _db.SavedLocations.AnyAsync(l => l.LocationId == locationId))
			{
				_db.SavedLocations.Add(new SavedLocation
				{
					LocationId = locationId,
					Name = name,
					CreatedAt = DateTime.UtcNow
				});
				await _db.SaveChangesAsync();
			}

			return Json(new { success = true, id = locationId, name = name });
		}

		// ==========================================================
		// 1. ОЗВУЧКА ТЕКСТА ПОСТА В ГОЛОСОВОЙ ФАЙЛ ДЛЯ TELEGRAM
		// ==========================================================
		[HttpPost("voice/from-text")]
		public async Task<IActionResult> GenerateVoiceFromText([FromBody] PlannerTextToVoiceDto dto)
		{
			if (string.IsNullOrWhiteSpace(dto?.Text))
				return BadRequest(new { success = false, error = "Введите текст поста для озвучки." });

			var profile = await _db.Profile
				.Include(p => p.VoiceSetting)
				.FirstOrDefaultAsync(p => p.Id == dto.ProfileId);

			if (profile == null)
				return NotFound(new { success = false, error = "Профиль не найден." });

			var voiceSetting = profile.VoiceSetting ?? new ProfileVoiceSetting
			{
				ProfileId = profile.Id,
				VoiceName = "Tavi",
				Style = "Whisper",
				Temperature = 1.45,
				Provider = "Gemini"
			};

			try
			{
				byte[] rawAudio;
				try
				{
					rawAudio = await _voiceService.GenerateVoiceAudioAsync(dto.Text.Trim(), voiceSetting, profile.Name);
				}
				catch (Exception ex) when (ex.Message.Contains("429") || ex.Message.Contains("ResourceExhausted") || ex.Message.Contains("quota"))
				{
					return StatusCode(429, new { success = false, error = "Превышен минутный лимит запросов к Google AI. Подождите 30 секунд." });
				}

				byte[] wavAudio = EnsureWavHeader(rawAudio, 24000, 1, 16);
				string fileName = $"voice_{DateTime.UtcNow.Ticks}.wav";

				return File(wavAudio, "audio/wav", fileName);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "❌ [Planner Voice] Ошибка генерации войса из текста поста");
				return BadRequest(new { success = false, error = "Ошибка озвучки: " + ex.Message });
			}
		}

		// ==========================================================
		// 2. ЗАПИСЬ С МИКРОФОНА ➔ РАСПОЗНАВАНИЕ ➔ ГОЛОС ПЕРСОНАЖА ДЛЯ ПОСТА
		// ==========================================================
		[HttpPost("voice/from-mic")]
		[RequestSizeLimit(20 * 1024 * 1024)]
		public async Task<IActionResult> TransformMicToVoice(IFormFile audioFile, [FromForm] int profileId)
		{
			if (audioFile == null || audioFile.Length == 0)
				return BadRequest(new { success = false, error = "Аудиозапись не получена." });

			var profile = await _db.Profile
				.Include(p => p.VoiceSetting)
				.FirstOrDefaultAsync(p => p.Id == profileId);

			if (profile == null)
				return NotFound(new { success = false, error = "Профиль не найден." });

			var voiceSetting = profile.VoiceSetting ?? new ProfileVoiceSetting
			{
				ProfileId = profile.Id,
				VoiceName = "Tavi",
				Style = "Whisper",
				Temperature = 1.45,
				Provider = "Gemini"
			};

			try
			{
				using var ms = new MemoryStream();
				await audioFile.CopyToAsync(ms);
				string base64Audio = Convert.ToBase64String(ms.ToArray());

				// Распознаем речь с живыми эмоциями (<laugh>, <sigh>...)
				string recognizedText;
				try
				{
					recognizedText = await _aiService.GeminiAudioToText(base64Audio, null);
				}
				catch (Exception ex) when (ex.Message.Contains("429") || ex.Message.Contains("ResourceExhausted") || ex.Message.Contains("quota"))
				{
					return StatusCode(429, new { success = false, error = "Превышен лимит запросов к Google AI. Подождите 30 секунд." });
				}

				if (string.IsNullOrWhiteSpace(recognizedText))
					return BadRequest(new { success = false, error = "Не удалось распознать слова. Скажите чуть громче." });

				// Синтезируем голос персонажа
				byte[] rawAudio = await _voiceService.GenerateVoiceAudioAsync(recognizedText, voiceSetting, profile.Name);
				byte[] wavAudio = EnsureWavHeader(rawAudio, 24000, 1, 16);
				string fileName = $"voice_{DateTime.UtcNow.Ticks}.wav";

				return File(wavAudio, "audio/wav", fileName);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "❌ [Planner Voice] Ошибка преобразования голоса");
				return BadRequest(new { success = false, error = "Ошибка генерации: " + ex.Message });
			}
		}

		private static byte[] EnsureWavHeader(byte[] pcmData, int sampleRate = 24000, short channels = 1, short bitsPerSample = 16)
		{
			if (pcmData.Length >= 4 && pcmData[0] == 0x52 && pcmData[1] == 0x49 && pcmData[2] == 0x46 && pcmData[3] == 0x46)
				return pcmData;

			int byteRate = sampleRate * channels * (bitsPerSample / 8);
			short blockAlign = (short)(channels * (bitsPerSample / 8));
			int totalDataLen = pcmData.Length;
			int totalAudioLen = totalDataLen + 36;

			using var outStream = new MemoryStream();
			using var writer = new BinaryWriter(outStream);

			writer.Write(new char[] { 'R', 'I', 'F', 'F' });
			writer.Write(totalAudioLen);
			writer.Write(new char[] { 'W', 'A', 'V', 'E' });
			writer.Write(new char[] { 'f', 'm', 't', ' ' });
			writer.Write(16);
			writer.Write((short)1);
			writer.Write(channels);
			writer.Write(sampleRate);
			writer.Write(byteRate);
			writer.Write(blockAlign);
			writer.Write(bitsPerSample);
			writer.Write(new char[] { 'd', 'a', 't', 'a' });
			writer.Write(totalDataLen);
			writer.Write(pcmData);

			return outStream.ToArray();
		}

		public class PlannerTextToVoiceDto
		{
			public int ProfileId { get; set; }
			public string Text { get; set; } = string.Empty;
		}

		private bool FillNetworkData(BlogPost post, string networkType, List<string> selectedNetworks, string caption, int? botId = null)
		{
			// 1. ЗАЩИТА: Если текст не ввели, заменяем null на пустую строку ""
			var safeCaption = caption ?? string.Empty;

			bool hasSpoilerTelegram = Request.Form["hasSpoilerTelegram"] == "true";
			bool isVideoNoteTelegram = Request.Form["isVideoNoteTelegram"] == "true";
			string? tgButtonText = Request.Form["tgButtonText"].FirstOrDefault();
			string? tgButtonUrl = Request.Form["tgButtonUrl"].FirstOrDefault();
			string? firstComment = Request.Form["firstComment"].ToString();
			if (string.IsNullOrWhiteSpace(firstComment)) firstComment = null;

			// Страховка: если строка уже пришла с запятыми из-за дубля полей формы — берем первую часть
			if (!string.IsNullOrEmpty(tgButtonText) && tgButtonText.Contains(","))
				tgButtonText = tgButtonText.Split(',')[0].Trim();

			if (!string.IsNullOrEmpty(tgButtonUrl) && tgButtonUrl.Contains(","))
				tgButtonUrl = tgButtonUrl.Split(',')[0].Trim();

			string? locationId = Request.Form["locationId"].ToString();
			string? locationName = Request.Form["locationName"].ToString();
			if (string.IsNullOrWhiteSpace(locationId)) { locationId = null; locationName = null; }

			// Читаем параметры платного поста для Telegram
			bool isPaidTelegram = Request.Form["isPaidTelegram"] == "true";
			int.TryParse(Request.Form["priceTelegram"], out int priceTelegram);
			if (priceTelegram <= 0) priceTelegram = 50;

			// Читаем выбранный статус приватности для YouTube (public / unlisted / private)
			string youtubePrivacy = Request.Form["youtubePrivacy"].ToString();
			if (string.IsNullOrWhiteSpace(youtubePrivacy)) youtubePrivacy = "public";

			// Флаг: одинаковые ли настройки звезд для всех каналов (по умолчанию true)
			bool isUnifiedTelegramPaid = Request.Form["isUnifiedTelegramPaid"] != "false";
			// Флаг единого режима для кнопок-ссылок
			bool isUnifiedTelegramButton = Request.Form["isUnifiedTelegramButton"].FirstOrDefault() != "false";

			if (networkType == "All")
			{
				if (selectedNetworks == null || selectedNetworks.Count == 0)
				{
					return false;
				}

				foreach (var key in post.Networks.Keys.ToList())
				{
					if (!selectedNetworks.Contains(key))
					{
						post.Networks[key] = new NetworkPostData { Status = SocialStatus.None, Caption = "" };
					}
				}

				foreach (var netKey in selectedNetworks)
				{
					var parts = netKey.Split('_');
					if (Enum.TryParse<NetworkType>(parts[0], out var parsedNet))
					{
						var specificCaption = Request.Form[$"caption_{netKey}"].ToString();

						// Защита от null для раздельных текстов
						var finalCaption = string.IsNullOrEmpty(specificCaption) ? safeCaption : specificCaption;
						finalCaption ??= string.Empty;

						bool isTg = parsedNet == NetworkType.TelegramChannel || parsedNet == NetworkType.TelegramPublic;
						bool isInstaOrFb = parsedNet == NetworkType.Instagram || parsedNet == NetworkType.Facebook;

						// РАСЧЕТ ЗВЕЗД ДЛЯ КОНКРЕТНОГО КАНАЛА:
						bool channelIsPaid = isPaidTelegram;
						int channelPrice = priceTelegram;

						if (isTg && !isUnifiedTelegramPaid)
						{
							// Если включен РАЗДЕЛЬНЫЙ режим, берем индивидуальные параметры этого канала:
							channelIsPaid = Request.Form[$"isPaid_{netKey}"] == "true";
							if (int.TryParse(Request.Form[$"price_{netKey}"], out int p) && p > 0)
							{
								channelPrice = Math.Clamp(p, 1, 2500);
							}
							else
							{
								channelPrice = 50;
							}
						}

						bool isYouTube = parsedNet == NetworkType.YouTube;

						if (post.Networks.ContainsKey(netKey))
						{
							post.Networks[netKey].Caption = finalCaption;
							post.Networks[netKey].FirstComment = isTg ? null : firstComment;


							if (isTg)
							{
								// РАСЧЕТ КНОПКИ ДЛЯ КОНКРЕТНОГО КАНАЛА:
								string? channelButtonText = tgButtonText;
								string? channelButtonUrl = tgButtonUrl;

								if (!isUnifiedTelegramButton)
								{
									// Если включен РАЗДЕЛЬНЫЙ режим, считываем индивидуальные поля этого канала:
									channelButtonText = Request.Form[$"tgButtonText_{netKey}"].FirstOrDefault();
									channelButtonUrl = Request.Form[$"tgButtonUrl_{netKey}"].FirstOrDefault();

									if (!string.IsNullOrEmpty(channelButtonText) && channelButtonText.Contains(","))
										channelButtonText = channelButtonText.Split(',')[0].Trim();

									if (!string.IsNullOrEmpty(channelButtonUrl) && channelButtonUrl.Contains(","))
										channelButtonUrl = channelButtonUrl.Split(',')[0].Trim();
								}

								post.Networks[netKey].HasSpoiler = hasSpoilerTelegram;
								post.Networks[netKey].IsPaid = channelIsPaid;
								post.Networks[netKey].Price = channelIsPaid ? channelPrice : 0;
								post.Networks[netKey].IsVideoNote = isVideoNoteTelegram;
								post.Networks[netKey].ButtonText = string.IsNullOrWhiteSpace(channelButtonText) ? null : channelButtonText.Trim();
								post.Networks[netKey].ButtonUrl = string.IsNullOrWhiteSpace(channelButtonUrl) ? null : channelButtonUrl.Trim();
							}

							if (isInstaOrFb)
							{
								post.Networks[netKey].LocationId = locationId;
								post.Networks[netKey].LocationName = locationName;
							}

							post.Networks[netKey].PrivacyStatus = isYouTube ? youtubePrivacy : "public";

							// ЕСЛИ БЫЛ В ОШИБКЕ ИЛИ НОВЫЙ — СБРАСЫВАЕМ В PENDING!
							if (post.Networks[netKey].Status == SocialStatus.None || post.Networks[netKey].Status == SocialStatus.Error)
							{
								post.Networks[netKey].Status = SocialStatus.Pending;
							}
						}
						else
						{
							post.Networks[netKey] = new NetworkPostData
							{
								Status = SocialStatus.Pending,
								Caption = finalCaption,
								FirstComment = isTg ? null : firstComment,
								IsPaid = isTg && channelIsPaid,
								Price = (isTg && channelIsPaid) ? channelPrice : 0,
								IsVideoNote = isTg && isVideoNoteTelegram,
								ButtonText = isTg && !string.IsNullOrWhiteSpace(tgButtonText) ? tgButtonText.Trim() : null,
								ButtonUrl = isTg && !string.IsNullOrWhiteSpace(tgButtonUrl) ? tgButtonUrl.Trim() : null,
								LocationId = isInstaOrFb ? locationId : null,
								LocationName = isInstaOrFb ? locationName : null,
								PrivacyStatus = isYouTube ? youtubePrivacy : "public",
								HasSpoiler = isTg && hasSpoilerTelegram,
							};
						}
					}
				}
			}
			else
			{
				if (Enum.TryParse<NetworkType>(networkType, out var parsedNet))
				{
					var finalBotId = botId ?? FindFirstActiveBotId(post.ProfileId, parsedNet);
					var netKey = $"{networkType}_{finalBotId}";

					bool isYouTube = parsedNet == NetworkType.YouTube;
					bool isTg = parsedNet == NetworkType.TelegramChannel || parsedNet == NetworkType.TelegramPublic;
					bool isCurrentInstaOrFb = parsedNet == NetworkType.Instagram || parsedNet == NetworkType.Facebook;

					if (post.Networks.ContainsKey(netKey))
					{
						post.Networks[netKey].Caption = safeCaption;
						post.Networks[netKey].FirstComment = isTg ? null : firstComment;
						if (isTg)
						{
							post.Networks[netKey].HasSpoiler = hasSpoilerTelegram;
							post.Networks[netKey].IsPaid = isPaidTelegram;
							post.Networks[netKey].Price = isPaidTelegram ? priceTelegram : 0;
							post.Networks[netKey].IsVideoNote = isVideoNoteTelegram;
							post.Networks[netKey].ButtonText = string.IsNullOrWhiteSpace(tgButtonText) ? null : tgButtonText.Trim();
							post.Networks[netKey].ButtonUrl = string.IsNullOrWhiteSpace(tgButtonUrl) ? null : tgButtonUrl.Trim();
						}

						if (isCurrentInstaOrFb)
						{
							post.Networks[netKey].LocationId = locationId;
							post.Networks[netKey].LocationName = locationName;
						}

						// ЕСЛИ БЫЛ В ОШИБКЕ ИЛИ НОВЫЙ — СБРАСЫВАЕМ В PENDING!
						if (post.Networks[netKey].Status == SocialStatus.None || post.Networks[netKey].Status == SocialStatus.Error)
						{
							post.Networks[netKey].Status = SocialStatus.Pending;
						}
					}
					else
					{
						post.Networks[netKey] = new NetworkPostData
						{
							Status = SocialStatus.Pending,
							Caption = safeCaption, // <-- Используем safeCaption
							IsPaid = isTg && isPaidTelegram,
							Price = (isTg && isPaidTelegram) ? priceTelegram : 0,
							IsVideoNote = isVideoNoteTelegram,
							ButtonText = string.IsNullOrWhiteSpace(tgButtonText) ? null : tgButtonText.Trim(),
							ButtonUrl = string.IsNullOrWhiteSpace(tgButtonUrl) ? null : tgButtonUrl.Trim(),
							FirstComment = isTg ? null : firstComment,
							LocationId = isCurrentInstaOrFb ? locationId : null,
							LocationName = isCurrentInstaOrFb ? locationName : null,
							PrivacyStatus = isYouTube ? youtubePrivacy : "public",
							HasSpoiler = isTg && hasSpoilerTelegram,
						};
					}
				}
			}

			return true;
		}

		private int FindFirstActiveBotId(int profileId, NetworkType netType)
		{
			var profile = _db.Profile
				.Include(p => p.InstagramSettingsList)
				.Include(p => p.FacebookSettingsList)
				.Include(p => p.ThreadsSettingsList)
				.Include(p => p.XSettingsList)
				.Include(p => p.TelegramUserBotSettingsList)
				.Include(p => p.TelegramChannelSettingsList)
				.Include(p => p.TelegramSettings)
				.Include(p => p.BlueSkySettingsList)
				.Include(p => p.YouTubeSettingsList)
				.FirstOrDefault(p => p.Id == profileId);

			if (profile == null) return 0;

			switch (netType)
			{
				case NetworkType.Instagram:
					return profile.InstagramSettingsList.FirstOrDefault(x => x.IsActive)?.Id ?? 0;
				case NetworkType.Facebook:
					return profile.FacebookSettingsList.FirstOrDefault(x => x.IsActive)?.Id ?? 0;
				case NetworkType.Threads:
					return profile.ThreadsSettingsList.FirstOrDefault(x => x.IsActive)?.Id ?? 0;
				case NetworkType.X:
					return profile.XSettingsList.FirstOrDefault(x => x.IsActive)?.Id ?? 0;
				case NetworkType.TelegramPublic:
					return profile.TelegramUserBotSettingsList.FirstOrDefault(x => x.IsActive)?.Id ?? 0;
				case NetworkType.TelegramChannel:
					return profile.TelegramChannelSettingsList.FirstOrDefault(x => x.IsActive)?.Id ?? 0;
				case NetworkType.BlueSky:
					return profile.BlueSkySettingsList.FirstOrDefault(x => x.IsActive)?.Id ?? 0;
				case NetworkType.YouTube: // 2. ДОБАВЛЯЕМ ПОИСК АКТИВНОГО КАНАЛА
					return profile.YouTubeSettingsList.FirstOrDefault(x => x.IsActive)?.Id ?? 0;
				default:
					return 0;
			}
		}

		private async Task TriggerPostPublishingNowAsync()
		{
			try
			{
				var scheduler = await _schedulerFactory.GetScheduler();
				await scheduler.TriggerJob(new JobKey("PostPublishingJob"));
				_logger.LogInformation("🚀 [Planner] Запущена немедленная публикация (TriggerJob: PostPublishingJob).");
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "⚠️ [Planner] Не удалось мгновенно запустить PostPublishingJob (пост выйдет на ближайшем плановом тике).");
			}
		}
	}
}