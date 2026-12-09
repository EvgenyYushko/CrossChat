using System.Security.Claims;
using CrossChat.Data;
using CrossChat.Data.Entities;
using CrossChat.Integrations.Helpers;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Models;
using CrossChat.Integrations.Services.Telegram;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TL;

namespace CrossChat.Controllers;

[Authorize]
[Route("telegram-user")]
public class TelegramUserController : BaseController
{
	private readonly AppDbContext _db;
	private readonly ILogger<TelegramUserController> _logger;
	private readonly ITelegramUserBotService _telegramUserBotService;
	private readonly TelegramUserBotRegistry _registry;

	public TelegramUserController(
		AppDbContext db,
		ITelegramUserBotService telegramUserBotService,
		TelegramUserBotRegistry registry,
		ILogger<TelegramUserController> logger)
	{
		_db = db;
		_telegramUserBotService = telegramUserBotService;
		_registry = registry;
		_logger = logger;
	}

	[HttpGet]
	public async Task<IActionResult> Index(int? botId)
	{
		if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
			return Redirect("/auth/login");

		TelegramUserBotSettings? settings = null;
		if (botId.HasValue)
		{
			settings = await _db.TelegramUsersBotSettings
				.Include(p => p.Profile)
				.FirstOrDefaultAsync(s => s.Id == botId.Value && s.UserId == userId);
		}

		ViewBag.Profiles = await _db.Profile
			.Where(p => p.UserId == userId)
			.ToListAsync();

		return View(settings);
	}

	[HttpPost("connect")]
	public async Task<IActionResult> Connect(UserBotDto input)
	{
		if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
			return Redirect("/auth/login");

		int profileId = await GetActiveProfileIdSafeAsync(_db, userId);
		if (profileId == 0)
			return RedirectToAction("Profile", "Auth");

		var dbEntry = new TelegramUserBotSettings
		{
			UserId = userId,
			DcId = input.DcId,
			AuthKey = input.AuthKey?.Trim() ?? "",
			TgUserId = input.TgUserId,
			ProxyHost = input.ProxyHost?.Trim(),
			ProxyPort = input.ProxyPort,
			ProxyUser = input.ProxyUser?.Trim(),
			ProxyPass = input.ProxyPass?.Trim(),
			TgUserName = input.TgUserName ?? "",
			SystemPrompt = "Ты вежливый ассистент.",
			IsActive = true,
			ProfileId = profileId
		};

		_db.TelegramUsersBotSettings.Add(dbEntry);
		await _db.SaveChangesAsync();

		try
		{
			input.Id = dbEntry.Id;

			var tempClient = await _telegramUserBotService.CreateAndConnectAsync(input);
			if (tempClient == null)
				throw new InvalidOperationException("UserBot отключён в Development-режиме.");

			try
			{
				var users = await tempClient.Users_GetUsers(TL.InputUser.Self);
				UserBotHelper.ForceSaveSession(tempClient);
				dbEntry.TgUserName = users?.FirstOrDefault()?.MainUsername ?? "";
			}
			finally
			{
				tempClient.Dispose();
			}

			await Task.Delay(100);
			dbEntry.SessionData = await _telegramUserBotService.GetSessionBytesAsync(dbEntry.Id);
			await _db.SaveChangesAsync();

			// Сразу запускаем рабочий клиент в Registry без рестарта сервера
			var liveDto = new UserBotDto
			{
				Id = dbEntry.Id,
				AuthKey = dbEntry.AuthKey,
				DcId = dbEntry.DcId,
				ProxyHost = dbEntry.ProxyHost,
				ProxyPort = dbEntry.ProxyPort,
				ProxyUser = dbEntry.ProxyUser,
				ProxyPass = dbEntry.ProxyPass,
				TgUserId = dbEntry.TgUserId,
				SessionBytes = dbEntry.SessionData
			};

			var liveClient = await _telegramUserBotService.CreateAndConnectAsync(liveDto);
			if (liveClient != null)
			{
				_registry.ActiveClients[dbEntry.Id] = liveClient;
			}

			_logger.LogInformation("[UserBot] Аккаунт {TgUserId} подключен, сессия сохранена и запущена в Registry.", dbEntry.TgUserId);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "[UserBot] Ошибка при первой инициализации. Удаляем битую запись #{BotId}.", dbEntry.Id);
			_db.TelegramUsersBotSettings.Remove(dbEntry);
			await _db.SaveChangesAsync();
			return RedirectToAction("Index", new { error = "connection_failed" });
		}

		return RedirectToAction("Index", new { botId = input.Id });
	}

	[HttpPost("update")]
	public async Task<IActionResult> Update(
		int botId,
		string? systemPrompt,
		string? ProxyHost,
		int? ProxyPort,
		string? ProxyUser,
		string? ProxyPass,
		int profileId)
	{
		if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
			return Redirect("/auth/login");

		var isActiveRaw = Request.Form["isActive"].ToString();
		bool isActive = isActiveRaw.Contains("true");

		var settings = await _db.TelegramUsersBotSettings
			.FirstOrDefaultAsync(s => s.Id == botId && s.UserId == userId);

		if (settings == null) return NotFound();

		settings.SystemPrompt = systemPrompt ?? "";
		settings.IsActive = isActive;
		settings.ProxyHost = ProxyHost?.Trim();
		settings.ProxyPort = ProxyPort;
		settings.ProxyUser = ProxyUser?.Trim();
		settings.ProxyPass = ProxyPass?.Trim();
		settings.ProfileId = profileId;

		await _db.SaveChangesAsync();
		// Синхронизируем живое подключение в Registry (включение/отключение/смена прокси без рестарта)
		if (_registry.ActiveClients.TryRemove(botId, out var oldClient))
		{
			try { oldClient.Dispose(); } catch { }
		}

		if (settings.IsActive)
		{
			try
			{
				var liveDto = new UserBotDto
				{
					Id = settings.Id,
					AuthKey = settings.AuthKey,
					DcId = settings.DcId,
					ProxyHost = settings.ProxyHost,
					ProxyPort = settings.ProxyPort,
					ProxyUser = settings.ProxyUser,
					ProxyPass = settings.ProxyPass,
					TgUserId = settings.TgUserId,
					SessionBytes = settings.SessionData
				};

				var liveClient = await _telegramUserBotService.CreateAndConnectAsync(liveDto);
				if (liveClient != null)
				{
					_registry.ActiveClients[settings.Id] = liveClient;
				}
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "[UserBot] Не удалось переподключить бота #{BotId} после обновления настроек.", botId);
			}
		}
		_logger.LogInformation("[UserBot] Настройки для бота {BotId} обновлены пользователем.", botId);

		return RedirectToAction("Index", new { saved = "true", botId = botId });
	}

	[HttpPost("disconnect")]
	public async Task<IActionResult> Disconnect(int botId)
	{
		if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
			return Redirect("/auth/login");

		var settings = await _db.TelegramUsersBotSettings
			.FirstOrDefaultAsync(s => s.Id == botId && s.UserId == userId);

		if (settings != null)
		{
			if (_registry.ActiveClients.TryRemove(botId, out var activeClient))
			{
				try { activeClient.Dispose(); } catch { }
			}

			_db.TelegramUsersBotSettings.Remove(settings);
			await _db.SaveChangesAsync();

			string path = Path.Combine(Path.GetTempPath(), $"userbot_{botId}.session");
			if (System.IO.File.Exists(path))
			{
				try { System.IO.File.Delete(path); } catch { }
			}

			_logger.LogInformation("[UserBot] Аккаунт {BotId} полностью удален.", botId);
		}

		return RedirectToAction("Profile", "Auth");
	}
}