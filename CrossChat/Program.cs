using System.Security.Claims;
using CrossChat.BackgroundServices;
using CrossChat.Controllers;
using CrossChat.Data;
using CrossChat.Helpers;
using CrossChat.Hubs;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Interfaces.Google;
using CrossChat.Integrations.Models;
using CrossChat.Integrations.Models.Site;
using CrossChat.Integrations.Services;
using CrossChat.Integrations.Services.Google;
using CrossChat.Integrations.Services.Telegram;
using CrossChat.Models;
using CrossChat.Services;
using CrossChat.Services.Base;
using CrossChat.Worker.Jobs;
using CrossChat.Worker.Models;
using MassTransit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Console;
using Quartz;
using Resend;
using StackExchange.Redis;
using Telegram.Bot;
using static CrossChat.Infrastructure.Constants.AppConstants;
using static CrossChat.Infrastructure.Constants.EnvConstants;
using static CrossChat.Worker.WorkerInstaller;

string GEMINI_API_KEY = "GEMINI_API_KEY";
string TELEGRAM_BOT_TOKEN = "TELEGRAM_BOT_TOKEN";
string RESEND_API_TOKEN = "RESEND_API_TOKEN";

var builder = WebApplication.CreateBuilder(args);

// --- ИСПРАВЛЕНИЕ: ПОДКЛЮЧАЕМ КОНФИГ В САМОМ НАЧАЛЕ ---
// Сначала загружаем секретный файл, чтобы настройки стали доступны
builder.Configuration.AddJsonFile("/etc/secrets/SocialMedia", optional: true, reloadOnChange: true);

// Регистрируем настройки в DI (чтобы использовать через IOptions<T>)
builder.Services.Configure<SocialMediaSettings>(builder.Configuration.GetSection("SocialMedia"));
builder.Services.Configure<ExternalHostingsSettings>(builder.Configuration.GetSection("ExternalHostingsSettings"));
builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("EmailSettings"));

GetConfigOrThrow(TELEGRAM_ADMIN_ID);

var connectionString = Environment.GetEnvironmentVariable("DB_URL_POSTGRESQL");
if (string.IsNullOrEmpty(connectionString))
{
	connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
}

// Разрешает сохранять даты в любом формате без ошибок
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

builder.Services.AddDbContext<AppDbContext>(options =>
	options.UseNpgsql(connectionString, npgsqlOptions =>
	{
		// ВАЖНО: Указываем, что миграции лежат в проекте с данными, а не в Web
		npgsqlOptions.MigrationsAssembly("CrossChat.Data");

		npgsqlOptions.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);

		// ВАЖНО: Устойчивость к сбоям сети (Retry Policy)
		npgsqlOptions.EnableRetryOnFailure(
			maxRetryCount: 5,
			maxRetryDelay: TimeSpan.FromSeconds(10),
			errorCodesToAdd: null);
	})
);

builder.Services.AddControllers();

// 1. == НАСТРОЙКА REDIS ==
// Теперь этот метод найдет значение, так как файл уже загружен выше
// 1. Получаем строку подключения из конфига


// 2. Создаем подключение (Multiplexer)
// Мы делаем это прямо здесь, чтобы использовать его для DataProtection

var redisConnString = GetConfigOrThrow("ExternalHostingsSettings:Redis");
var redisMultiplexer = ConnectionMultiplexer.Connect(redisConnString);

builder.Services.AddSingleton<IConnectionMultiplexer>(redisMultiplexer);
builder.Services.AddSingleton<TelegramUserBotRegistry>();
builder.Services.AddSingleton<ITelegramBotClient>(provider =>
{
	var token = GetConfigOrThrow(TELEGRAM_BOT_TOKEN);
	return new TelegramBotClient(token);
});

builder.Services.AddScoped<IGoogleDriveUploader>(provider =>
{
	var serviceAccountJson = GetConfigOrThrow(GOOGLE_DRIVE_SERVICE_ACCOUNT_JSON);
	return new GoogleDriveUploader(serviceAccountJson);
});

builder.Services.AddScoped<TelegramSystemWebhookController>();

builder.Services.AddDataProtection()
	.PersistKeysToStackExchangeRedis(() => redisMultiplexer.GetDatabase(), "DataProtection-Keys")
	.SetApplicationName("CrossChat");

var rabbitMqUrl = GetConfigOrThrow("ExternalHostingsSettings:RabbitMq");

// 1. == ДОБАВЛЯЕМ QUARTZ ==
builder.Services.AddQuartz(q =>
{
	q.UseMicrosoftDependencyInjectionJobFactory();

	var jobKey = new JobKey("TokenRefreshJob");
	q.AddJob<TokenRefreshJob>(opts => opts.WithIdentity(jobKey));

	q.AddTrigger(opts => opts
		.ForJob(jobKey)
		.WithIdentity("TokenRefreshJob-Trigger")
		.WithCronSchedule("0 32 * * * ?"));

	// 2
	var joBlueSkybKey = new JobKey("BluesSkyAnswerJob");
	q.AddJob<BluesSkyAnswerJob>(opts => opts.WithIdentity(joBlueSkybKey));

	q.AddTrigger(opts => opts
	   .ForJob(joBlueSkybKey)
	   .WithIdentity("BluesSkyAnswerJob-Trigger")
	   .WithCronSchedule("0 15,30,45,59 * * * ?"));

	// 4
	var postKey = new JobKey("PostPublishingJob");
	q.AddJob<PostPublishingJob>(opts => opts.WithIdentity(postKey));

	q.AddTrigger(opts => opts
		.ForJob(postKey)
		.WithIdentity("PostPublishingJob-Trigger")
		.WithSimpleSchedule(x => x
			.WithIntervalInSeconds(120) // скекунд
			.RepeatForever()));

	// 5
	var tgKey = new JobKey(nameof(TelegramChanelMaintanensJob));
	q.AddJob<TelegramChanelMaintanensJob>(opts => opts.WithIdentity(tgKey));

	q.AddTrigger(opts => opts
		.ForJob(tgKey)
		.WithIdentity($"{nameof(TelegramChanelMaintanensJob)}-Trigger")
		.WithCronSchedule("0 0 0 * * ?"));

	// 6
	var storyJobKey = new JobKey(nameof(InstagramDailyStoryJob));
	q.AddJob<InstagramDailyStoryJob>(opts => opts.WithIdentity(storyJobKey));
	q.AddTrigger(opts => opts
		.ForJob(storyJobKey)
		.WithIdentity($"{nameof(InstagramDailyStoryJob)}-Trigger")
		.WithSimpleSchedule(x => x.WithIntervalInMinutes(2).RepeatForever()));

	// 7
	// Регистрация авто-радара трендов
	var radarJobKey = new JobKey(nameof(TrendRadarSyncJob));
	q.AddJob<TrendRadarSyncJob>(opts => opts.WithIdentity(radarJobKey));
	q.AddTrigger(opts => opts
		.ForJob(radarJobKey)
		.WithIdentity($"{nameof(TrendRadarSyncJob)}-Trigger")
		.WithSimpleSchedule(x => x.WithIntervalInHours(4).RepeatForever()));

	// 8
	// Регистрация плановой ночной очистки архивных постов
	var cleanupJobKey = new JobKey(nameof(PostCleanupJob));
	q.AddJob<PostCleanupJob>(opts => opts.WithIdentity(cleanupJobKey));
	q.AddTrigger(opts => opts
		.ForJob(cleanupJobKey)
		.WithIdentity($"{nameof(PostCleanupJob)}-Trigger")
		// Запуск раз в сутки (каждые 24 часа):
		.WithSimpleSchedule(x => x.WithIntervalInHours(24).RepeatForever()));

	// 9
	var fbStoryJobKey = new JobKey(nameof(FacebookDailyStoryJob));
	q.AddJob<FacebookDailyStoryJob>(opts => opts.WithIdentity(fbStoryJobKey));
	q.AddTrigger(opts => opts
		.ForJob(fbStoryJobKey)
		.WithIdentity($"{nameof(FacebookDailyStoryJob)}-Trigger")
		.WithSimpleSchedule(x => x.WithIntervalInMinutes(2).RepeatForever()));

	// 10
	var youTubeStoryJobKey = new JobKey(nameof(YouTubeCommentsPollingJob));
	q.AddJob<YouTubeCommentsPollingJob>(opts => opts.WithIdentity(youTubeStoryJobKey));
	q.AddTrigger(opts => opts
		.ForJob(youTubeStoryJobKey)
		.WithIdentity($"{nameof(YouTubeCommentsPollingJob)}-Trigger")
		 .WithCronSchedule("0 */10 * ? * *"));

	// 11
	var driveGcKey = new JobKey(nameof(GoogleDriveMaintenanceJob));
	q.AddJob<GoogleDriveMaintenanceJob>(opts => opts.WithIdentity(driveGcKey));
	q.AddTrigger(opts => opts
		.ForJob(driveGcKey)
		.WithIdentity($"{nameof(GoogleDriveMaintenanceJob)}-Trigger")
		.WithCronSchedule("0 0 4 1 * ?"));

	// 12. Плановая ночная очистка архивных сообщений в чатах Инбокса (каждую ночь в 03:30)
	var inboxGcKey = new JobKey(nameof(InboxCleanupJob));
	q.AddJob<InboxCleanupJob>(opts => opts.WithIdentity(inboxGcKey));
	q.AddTrigger(opts => opts
		.ForJob(inboxGcKey)
		.WithIdentity($"{nameof(InboxCleanupJob)}-Trigger")
		// Запуск каждую ночь в 03:30 по расписанию:
		.WithCronSchedule("0 30 3 * * ?"));

	// 13. Авто-радар BlueSky: поиск постов по хештегам и умное комментирование (каждые 4 часа)
	var bskyRadarKey = new JobKey(nameof(BlueSkyHashtagEngagementJob));
	q.AddJob<BlueSkyHashtagEngagementJob>(opts => opts.WithIdentity(bskyRadarKey));
	q.AddTrigger(opts => opts
		.ForJob(bskyRadarKey)
		.WithIdentity($"{nameof(BlueSkyHashtagEngagementJob)}-Trigger")
		.WithSimpleSchedule(x => x.WithIntervalInHours(1).RepeatForever()));

	// 14. Еженедельный отчёт по БД и инфраструктуре Render (каждый понедельник в 07:10 UTC / 10:10 Минск)
	var statsJobKey = new JobKey(nameof(WeeklySystemStatsJob));
	q.AddJob<WeeklySystemStatsJob>(opts => opts.WithIdentity(statsJobKey));
	q.AddTrigger(opts => opts
		.ForJob(statsJobKey)
		.WithIdentity($"{nameof(WeeklySystemStatsJob)}-Trigger")
		.WithCronSchedule("0 10 7 ? * MON"));
});
builder.Services.AddQuartzHostedService(q => q.WaitForJobsToComplete = true);

// 2. === АВТОРИЗАЦИЯ ===
builder.Services.AddAuthentication(options =>
{
	options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
	options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme; // <-- БЫЛО GoogleDefaults!
})
.AddCookie(options =>
{
	options.LoginPath = "/auth/login";
	options.Events = new CookieAuthenticationEvents
	{
		OnValidatePrincipal = context =>
		{
			// Пропускаем временную куку Google на шаге коллбэка, чтобы AuthController успел заменить GoogleId на user.Id
			if (context.Request.Path.StartsWithSegments("/auth/google-response"))
				return Task.CompletedTask;

			var idStr = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
			if (string.IsNullOrEmpty(idStr) || !int.TryParse(idStr, out _))
			{
				context.RejectPrincipal();
				return context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
			}

			return Task.CompletedTask;
		}
	};
})
.AddGoogle(options =>
{
	// Берем ID и Secret из твоих секретов (appsettings/user-secrets)
	options.ClientId = GetConfigOrThrow("Google:ClientId");
	options.ClientSecret = GetConfigOrThrow("Google:ClientSecret");

	// Сохраняем токены (если потом захочешь обращаться к API Google)
	options.SaveTokens = true;
	options.ClaimActions.MapJsonKey("urn:google:picture", "picture", "url");

	options.Events.OnRemoteFailure = context =>
	{
		// Если произошла ошибка (нажали "Назад", протух токен и т.д.)
		context.Response.Redirect("/auth/login"); // Редиректим обратно на вход
		context.HandleResponse(); // Говорим "Я обработал ошибку, не падай"
		return Task.CompletedTask;
	};
});

// === НАСТРОЙКА MASSTRANSIT (RABBITMQ) ===
builder.Services.AddMassTransit(x =>
{
	x.AddWorkerConsumers();
	var geminiToken = GetConfigOrThrow(GEMINI_API_KEY);
	GetConfigOrThrow(TELEGRAM_API_ID);
	GetConfigOrThrow(TELEGRAM_API_HASH);

	var env = builder.Environment;
	string webRootPath = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
	string tempFolder = Path.Combine(webRootPath, "temp_media");

	var settings = new SiteSettings { TempFolder = tempFolder, AppUrl = APP_URL };

	x.AddWorkerServices(geminiToken, settings, builder.Configuration);

	x.AddQuartzConsumers();
	x.AddPublishMessageScheduler();

	x.UsingRabbitMq((context, cfg) =>
	{
		cfg.Host(rabbitMqUrl);
		cfg.UsePublishMessageScheduler();
		cfg.ConfigureEndpoints(context);
	});
});

builder.Services.AddLogging();
builder.Services.AddRazorPages();
builder.Services.AddHostedService<HealthCheckBackgroundService>();
builder.Services.AddHostedService<TelegramBackgroundService>();
builder.Services.AddHttpClient();
builder.Services.AddOpenApi();

builder.Logging.ClearProviders(); // Удаляем стандартные провайдеры
								  // Регистрируем наш форматтер и говорим консоли использовать его
builder.Logging.AddConsole(options => options.FormatterName = "clean")
	.AddConsoleFormatter<CleanConsoleFormatter, ConsoleFormatterOptions>();

builder.Services.AddDistributedMemoryCache(); // Нужно для сессий
builder.Services.AddSession(options =>
{
	options.IdleTimeout = TimeSpan.FromMinutes(10);
	options.Cookie.HttpOnly = true;
	options.Cookie.IsEssential = true;
});

// Добавляем SignalR в систему
// 🚀 НАСТРОЙКА SIGNALR: Пинг каждые 5 секунд спасает от таймаута Render (код 1006)
builder.Services.AddSignalR(options =>
{
	options.KeepAliveInterval = TimeSpan.FromSeconds(5);      // Шлем пинг каждые 5 сек
	options.ClientTimeoutInterval = TimeSpan.FromSeconds(30); // Ждем ответ до 30 сек
	options.EnableDetailedErrors = true;
});

// Регистрируем наш сервис логирования как Singleton
builder.Services.AddSingleton<IUserConsoleService, UserConsole>();
builder.Services.AddSingleton<IInstagramConsole, InstagramConsole>();
builder.Services.AddSingleton<IFaceBookConsole, FaceBookConsole>();
builder.Services.AddSingleton<IThreadsConsole, ThreadsConsole>();
builder.Services.AddSingleton<IXConsole, XConsole>();
builder.Services.AddSingleton<IBlueSkyConsole, BlueSkyConsole>();
builder.Services.AddSingleton<ITelegramChannelConsole, TelegramChannelConsole>();
builder.Services.AddSingleton<IEmailService, EmailService>();
builder.Services.AddScoped<IInboxService, InboxService>();
builder.Services.AddSingleton<ITtsProvider, GeminiTtsProvider>();
builder.Services.AddScoped<IVoiceService, VoiceService>();

builder.Services.Configure<YouTubeOptions>(options =>
{
	// Если ключи лежат в секции SocialMediaSettings:
	var section = builder.Configuration.GetSection("SocialMedia");
	options.ClientId = section["YouTubeClientId"] ?? "";
	options.ClientSecret = section["YouTubeClientSecret"] ?? "";
});
builder.Services.AddHttpClient<IYouTubeService, YouTubeService>();

builder.Services.Configure<ResendClientOptions>(options =>
{
	//https://resend.com/domains
	options.ApiToken = GetConfigOrThrow(RESEND_API_TOKEN);
});
builder.Services.AddHttpClient<IResend, ResendClient>();
builder.Services.AddTransient<IEmailService, EmailService>();

// Запрещаем падению фоновых сервисов (Telegram/Quartz) убивать весь веб-сервер:
builder.Services.Configure<HostOptions>(options =>
{
	options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
	var services = scope.ServiceProvider;
	var logger = services.GetRequiredService<ILogger<Program>>();

	if (app.Environment.IsDevelopment())
	{
		var controller = services.GetRequiredService<TelegramSystemWebhookController>();
		Task.Run(async () => await controller.RunLocalBotListener());
	}
	else
	{
		try
		{
			var telegramService = services.GetRequiredService<ITelegramService>();
			var botToken = GetConfigOrThrow(TELEGRAM_BOT_TOKEN);
			var webhookUrl = $"{APP_URL}/telegram-system/webhook";

			await telegramService.SetWebhookAsync(botToken, webhookUrl);
			logger.LogInformation("✅ [Telegram System] Вебхук успешно привязан с полным набором allowed_updates: {Url}", webhookUrl);
		}
		catch (Exception ex)
		{
			logger.LogError(ex, "❌ [Telegram System] Не удалось привязать вебхук при старте приложения.");
		}
	}

	try
	{
		var context = services.GetRequiredService<AppDbContext>();

		// Добавляем лог перед началом
		logger.LogInformation("⏳ Начинаю применение миграций...");

		// Получаем список миграций, которые нужно применить
		var pendingMigrations = await context.Database.GetPendingMigrationsAsync();
		if (pendingMigrations.Any())
		{
			logger.LogInformation($"Найдено {pendingMigrations.Count()} новых миграций. Применяю...");
			await context.Database.MigrateAsync();
			logger.LogInformation("✅ Миграции успешно применены!");
		}
		else
		{
			logger.LogInformation("👌 База данных уже актуальна (миграций нет).");
		}
	}
	catch (Exception ex)
	{
		logger.LogError(ex, "❌ КРИТИЧЕСКАЯ ОШИБКА МИГРАЦИИ БАЗЫ ДАННЫХ");
		// Не пробрасываем throw, чтобы приложение хотя бы запустилось и мы увидели логи
	}
}

if (app.Environment.IsDevelopment())
{
	app.MapOpenApi();
}

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
	ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});

app.UseSession();
app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseAuthentication(); // Кто ты?
app.UseAuthorization();  // Можно ли тебе сюда?
app.MapRazorPages();
app.MapControllers();
app.MapHub<LogHub>("/loghub");
app.MapHub<InboxHub>("/inboxHub");

app.Run();

string GetConfigOrThrow(string key)
{
	var value = builder.Configuration[key] ?? Environment.GetEnvironmentVariable(key);

	if (string.IsNullOrWhiteSpace(value))
	{
		throw new InvalidOperationException($"❌ ОШИБКА КОНФИГУРАЦИИ: Не найдена обязательная переменная '{key}'. Проверьте appsettings.json, User Secrets или порядок загрузки конфигов.");
	}
	return value;
}