using CrossChat.Data;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Models;
using Microsoft.EntityFrameworkCore;
using WTelegram;

namespace CrossChat.BackgroundServices;

public class TelegramBackgroundService : BackgroundService
{
	private readonly ITelegramUserBotService _telegramUserBotService;
	private readonly IServiceScopeFactory _serviceScopeFactory;
	private readonly ILogger<TelegramBackgroundService> _logger;
	private readonly List<Client> _activeClients = new();

	public TelegramBackgroundService(
		ITelegramUserBotService telegramUserBotService,
		IServiceScopeFactory serviceScopeFactory,
		ILogger<TelegramBackgroundService> logger)
	{
		_telegramUserBotService = telegramUserBotService;
		_serviceScopeFactory = serviceScopeFactory;
		_logger = logger;
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		try
		{
			//using var scope = _serviceScopeFactory.CreateScope();
			//var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

			//var bots = await db.TelegramUsersBotSettings
			//	.AsNoTracking()
			//	.Where(b => b.IsActive)
			//	.ToListAsync(stoppingToken);

			//foreach (var bot in bots)
			//{
			//	try
			//	{
			//		var dto = new UserBotDto
			//		{
			//			Id = bot.Id,
			//			AuthKey = bot.AuthKey,
			//			DcId = bot.DcId,
			//			ProxyHost = bot.ProxyHost,
			//			ProxyPort = bot.ProxyPort,
			//			ProxyUser = bot.ProxyUser,
			//			ProxyPass = bot.ProxyPass,
			//			TgUserId = bot.TgUserId, // ИСПРАВЛЕНО: было bot.UserId!
			//			SessionBytes = bot.SessionData
			//		};

			//		var client = await _telegramUserBotService.CreateAndConnectAsync(dto);
			//		if (client == null) continue; // Development режим

			//		_activeClients.Add(client);
			//		_logger.LogInformation("✅ [Telegram UserBot] Бот #{BotId} (@{User}) запущен.", bot.Id, bot.TgUserName);
			//	}
			//	catch (Exception ex)
			//	{
			//		_logger.LogError(ex, "❌ [Telegram UserBot] Не удалось запустить бота #{BotId}", bot.Id);
			//	}
			//}

			//await Task.Delay(Timeout.Infinite, stoppingToken);
		}
		catch (OperationCanceledException) { }
		finally
		{
			//foreach (var client in _activeClients)
			//{
			//	try { client.Dispose(); } catch { }
			//}
			//_activeClients.Clear();
		}
	}
}