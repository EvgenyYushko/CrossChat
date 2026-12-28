using System.Security.Claims;
using System.Text.Json;
using CrossChat.Data;
using CrossChat.Data.Entities;
using CrossChat.Integrations.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace CrossChat.Controllers
{
	[Authorize]
	[Route("telegram-secretary")]
	public class TelegramSecretaryController : BaseController
	{
		private readonly AppDbContext _db;
		private readonly IDatabase _redis;
		private readonly ILogger<TelegramSecretaryController> _logger;

		public TelegramSecretaryController(
			AppDbContext db,
			IConnectionMultiplexer redisMux,
			ILogger<TelegramSecretaryController> logger)
		{
			_db = db;
			_redis = redisMux.GetDatabase();
			_logger = logger;
		}

		[HttpGet]
		public async Task<IActionResult> Index(int? botId, int? profileId)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			TelegramSecretarySettings? settings = null;
			if (botId.HasValue)
			{
				settings = await _db.TelegramSecretarySettings
					.FirstOrDefaultAsync(s => s.Id == botId.Value && s.UserId == userId);
			}

			int targetProfileId = settings?.ProfileId
				?? profileId
				?? await GetActiveProfileIdSafeAsync(_db, userId);

			ViewBag.TargetProfileId = targetProfileId;
			ViewBag.Profiles = await _db.Profile
				.Where(p => p.UserId == userId)
				.ToListAsync();

			return View(settings);
		}

		[HttpPost("generate-link-code")]
		public async Task<IActionResult> GenerateLinkCode([FromQuery] int profileId)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			bool ownsProfile = await _db.Profile.AnyAsync(p => p.Id == profileId && p.UserId == userId);
			if (!ownsProfile) return Unauthorized();

			string code = Guid.NewGuid().ToString("N")[..8];
			string payload = JsonSerializer.Serialize(new { UserId = userId, ProfileId = profileId });

			await _redis.StringSetAsync($"tg_sec_link:{code}", payload, TimeSpan.FromMinutes(15));

			var deepLink = $"https://t.me/Croshub_bot?start=sec_{code}";
			return Json(new { link = deepLink });
		}

		[HttpPost("update")]
		public async Task<IActionResult> Update(int botId, int profileId, string? systemPrompt)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var settings = await _db.TelegramSecretarySettings
				.FirstOrDefaultAsync(s => s.Id == botId && s.UserId == userId);

			if (settings != null)
			{
				var isActiveRaw = Request.Form["isActive"].ToString();
				settings.IsActive = isActiveRaw.Contains("true");
				settings.SystemPrompt = systemPrompt ?? settings.SystemPrompt ?? "";

				if (await _db.Profile.AnyAsync(p => p.Id == profileId && p.UserId == userId))
				{
					settings.ProfileId = profileId;
				}

				await _db.SaveChangesAsync();
				_logger.LogInformation("✅ [TG Secretary] Настройки #{Id} (@{User}) обновлены.", settings.Id, settings.Username);
			}

			return RedirectToAction("Index", new { botId, saved = "true" });
		}

		[HttpPost("disconnect")]
		public async Task<IActionResult> Disconnect([FromForm] int botId)
		{
			var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

			var settings = await _db.TelegramSecretarySettings
				.FirstOrDefaultAsync(s => s.Id == botId && s.UserId == userId);

			if (settings != null)
			{
				await CleanupLinkedInboxAsync(NetworkType.TelegramSecretary, botId);
				int backProfileId = settings.ProfileId;
				_db.TelegramSecretarySettings.Remove(settings);
				await _db.SaveChangesAsync();

				_logger.LogInformation("❌ [TG Secretary] Аккаунт #{Id} отключён с сайта.", botId);
				return Redirect($"/profile?profileId={backProfileId}");
			}

			return RedirectToAction("Profile", "Auth");
		}
	}
}