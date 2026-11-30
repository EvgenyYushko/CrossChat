using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using CrossChat.Data;
using CrossChat.Integrations.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;
using StackExchange.Redis;

namespace CrossChat.Worker.Jobs;

[DisallowConcurrentExecution]
public class WeeklySystemStatsJob : IJob
{
	private readonly IServiceScopeFactory _scopeFactory;
	private readonly ITelegramService _telegramService;
	private readonly IRenderApiService _renderApi;
	private readonly IConnectionMultiplexer _redisMux;
	private readonly ILogger<WeeklySystemStatsJob> _logger;
	private readonly IHostEnvironment _env;
	private readonly IConfiguration _config;

	private const long DefaultDbQuotaBytes = 1024L * 1024 * 1024; // 1 ГБ
	private const double DefaultRenderBandwidthQuotaGb = 5.0;     // 5 ГБ Hobby

	public WeeklySystemStatsJob(
		IServiceScopeFactory scopeFactory,
		ITelegramService telegramService,
		IRenderApiService renderApi,
		IConnectionMultiplexer redisMux,
		ILogger<WeeklySystemStatsJob> logger,
		IHostEnvironment env,
		IConfiguration config)
	{
		_scopeFactory = scopeFactory;
		_telegramService = telegramService;
		_renderApi = renderApi;
		_redisMux = redisMux;
		_logger = logger;
		_env = env;
		_config = config;
	}

	public async Task Execute(IJobExecutionContext context)
	{
		bool isForced = context.MergedJobDataMap.ContainsKey("force") && context.MergedJobDataMap.GetBoolean("force");
		if (_env.IsDevelopment() && !isForced)
		{
			return;
		}

		await SendDatabaseStatsAsync();
		await SendRenderInfrastructureStatsAsync(context.CancellationToken);
	}

	private async Task SendDatabaseStatsAsync()
	{
		var stopwatch = Stopwatch.StartNew();
		_logger.LogInformation("📊 [Weekly Stats] Старт сбора статистики БД...");

		try
		{
			long totalDbBytes = 0;
			var tableStatsList = new List<TableStatItem>();

			using (var scope = _scopeFactory.CreateScope())
			{
				var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
				var connection = db.Database.GetDbConnection();

				if (connection.State != ConnectionState.Open)
					await connection.OpenAsync();

				using (var cmdSize = connection.CreateCommand())
				{
					cmdSize.CommandText = "SELECT pg_database_size(current_database());";
					totalDbBytes = Convert.ToInt64(await cmdSize.ExecuteScalarAsync());
				}

				using (var cmdTables = connection.CreateCommand())
				{
					cmdTables.CommandText = @"
						SELECT
							c.relname AS TableName,
							COALESCE(s.n_live_tup, 0) AS RowCount,
							pg_total_relation_size(c.oid) AS TotalBytes,
							pg_relation_size(c.oid) AS TableBytes,
							pg_indexes_size(c.oid) AS IndexBytes
						FROM pg_class c
						JOIN pg_namespace n ON n.oid = c.relnamespace
						LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
						WHERE n.nspname = 'public'
						  AND c.relkind = 'r'
						ORDER BY pg_total_relation_size(c.oid) DESC;";

					using var reader = await cmdTables.ExecuteReaderAsync();
					while (await reader.ReadAsync())
					{
						tableStatsList.Add(new TableStatItem
						{
							TableName = reader.GetString(0),
							RowCount = reader.GetInt64(1),
							TotalBytes = reader.GetInt64(2),
							TableBytes = reader.GetInt64(3),
							IndexBytes = reader.GetInt64(4)
						});
					}
				}
			}

			stopwatch.Stop();
			long quotaBytes = _config.GetValue<long?>("Database:QuotaBytes") ?? DefaultDbQuotaBytes;
			double usedPercent = quotaBytes > 0 ? ((double)totalDbBytes / quotaBytes) * 100.0 : 0;
			long freeBytes = Math.Max(0, quotaBytes - totalDbBytes);
			double freePercent = Math.Max(0, 100.0 - usedPercent);

			var sb = new StringBuilder();
			sb.AppendLine("📊 <b>ОТЧЁТ О СОСТОЯНИИ БАЗЫ ДАННЫХ</b> 🐘");
			sb.AppendLine();
			sb.AppendLine($"💾 <b>Занято:</b> <code>{FormatBytes(totalDbBytes)}</code> из <code>{FormatBytes(quotaBytes)}</code> ({usedPercent:F1}%)");
			sb.AppendLine($"📈 <b>Свободно:</b> <code>{FormatBytes(freeBytes)}</code> ({freePercent:F1}%)");
			sb.AppendLine($"🗂 <b>Всего таблиц:</b> {tableStatsList.Count} шт.");
			sb.AppendLine();
			sb.AppendLine("📋 <b>Топ-10 таблиц по весу:</b>");

			int rank = 1;
			foreach (var t in tableStatsList.Take(10))
			{
				double pct = totalDbBytes > 0 ? ((double)t.TotalBytes / totalDbBytes) * 100.0 : 0;
				sb.AppendLine($"{rank++}. <b>{WebUtility.HtmlEncode(t.TableName)}</b> — <code>{FormatBytes(t.TotalBytes)}</code> ({pct:F1}%)");
				sb.AppendLine($"   └ <i>Строк: {t.RowCount:N0} | Данные: {FormatBytes(t.TableBytes)} | Индексы: {FormatBytes(t.IndexBytes)}</i>");
			}

			sb.AppendLine();
			sb.AppendLine($"⏱ <b>Время проверки:</b> {stopwatch.Elapsed.TotalSeconds:F2} сек");
			sb.AppendLine($"📅 <b>Дата:</b> {DateTime.UtcNow:dd.MM.yyyy HH:mm} UTC");

			await _telegramService.SendMessageToAdmin(sb.ToString());
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "❌ [Weekly Stats] Ошибка сбора статистики БД");
			try { await _telegramService.SendMessageToAdmin($"⚠️ <b>Ошибка статистики БД:</b> <code>{WebUtility.HtmlEncode(ex.Message)}</code>"); } catch { }
		}
	}

	private async Task SendRenderInfrastructureStatsAsync(CancellationToken ct)
	{
		if (!_renderApi.IsConfigured)
		{
			_logger.LogInformation("ℹ️ [Render Stats] RENDER_API_KEY не задан — пропускаем отчёт по Render.");
			return;
		}

		try
		{
			var redisDb = _redisMux.GetDatabase();
			const string lastSyncKey = "render:bw:last_sync_utc";

			DateTime? lastSyncUtc = null;
			var lastSyncRaw = await redisDb.StringGetAsync(lastSyncKey);
			if (lastSyncRaw.HasValue && DateTime.TryParse(lastSyncRaw.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsedSync))
			{
				lastSyncUtc = parsedSync;
			}

			var snap = await _renderApi.CollectWeeklySnapshotAsync(lastSyncUtc, ct);
			string monthKeyPrefix = $"render:bw:month:{snap.CollectedAtUtc:yyyy-MM}";

			double total7dMb = 0;
			double totalMonthAccMb = 0;
			var srvLines = new StringBuilder();

			foreach (var s in snap.Services.OrderByDescending(x => x.Bandwidth7dMb))
			{
				total7dMb += s.Bandwidth7dMb;

				// Накапливаем дельту с начала месяца в Redis (TTL 40 дней)
				string srvMonthKey = $"{monthKeyPrefix}:{s.Id}";
				double prevMonthMb = 0;
				var prevVal = await redisDb.StringGetAsync(srvMonthKey);
				if (prevVal.HasValue && double.TryParse(prevVal.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var pm))
					prevMonthMb = pm;

				double newMonthMb = prevMonthMb + s.BandwidthDeltaMb;
				await redisDb.StringSetAsync(srvMonthKey, newMonthMb.ToString("F2", CultureInfo.InvariantCulture), TimeSpan.FromDays(40));
				totalMonthAccMb += newMonthMb;

				string statusIcon = s.Suspended ? "⏸" : (s.LastDeployStatus == "live" ? "🟢" : "🟡");
				string ramInfo = s.MemoryLimitMb > 0
					? $"{s.PeakMemoryMb:F0}/{s.MemoryLimitMb:F0} МБ ({(s.PeakMemoryMb / s.MemoryLimitMb) * 100:F0}%)"
					: $"{s.PeakMemoryMb:F0} МБ";
				string cpuInfo = s.CpuLimit > 0
					? $"{s.PeakCpu:F2}/{s.CpuLimit:F2} vCPU"
					: $"{s.PeakCpu:F2} vCPU";

				srvLines.AppendLine($"{statusIcon} <b>{WebUtility.HtmlEncode(s.Name)}</b> <i>({s.Plan})</i>");
				srvLines.AppendLine($"   ├ Трафик 7д: <code>{FormatMb(s.Bandwidth7dMb)}</code> | Накопл. мес: <code>{FormatMb(newMonthMb)}</code>");
				srvLines.AppendLine($"   ├ Пик за 7д: RAM <code>{ramInfo}</code> | CPU <code>{cpuInfo}</code>");

				string incidents = (s.FailuresCount > 0 || s.RestartsCount > 0 || s.FailedDeploysCount > 0 || s.PipelineExhausted)
					? $"⚠️ Сбоев: {s.FailuresCount}, рестартов: {s.RestartsCount}, падений деплоя: {s.FailedDeploysCount}" + (s.PipelineExhausted ? " (лимит билда!)" : "")
					: $"✅ Без сбоев (деплоев: {s.DeploysCount})";
				srvLines.AppendLine($"   └ {incidents}");
			}

			await redisDb.StringSetAsync(lastSyncKey, snap.CollectedAtUtc.ToString("O", CultureInfo.InvariantCulture), TimeSpan.FromDays(40));

			double bwQuotaGb = _config.GetValue<double?>("Render:BandwidthQuotaGb") ?? DefaultRenderBandwidthQuotaGb;
			double monthGb = totalMonthAccMb / 1024.0;
			double bwPct = bwQuotaGb > 0 ? (monthGb / bwQuotaGb) * 100.0 : 0;

			var msg = new StringBuilder();
			msg.AppendLine("☁️ <b>ЕЖЕНЕДЕЛЬНЫЙ ОТЧЁТ RENDER (7 ДНЕЙ)</b>");
			msg.AppendLine();
			msg.AppendLine($"🌐 <b>Трафик за 7 дн.:</b> <code>{FormatMb(total7dMb)}</code>");
			msg.AppendLine($"📆 <b>Накоплено за {snap.CollectedAtUtc:MM.yyyy}:</b> <code>{monthGb:F2} ГБ</code> / <code>{bwQuotaGb:F1} ГБ</code> ({bwPct:F0}%)");
			msg.AppendLine();
			msg.AppendLine("<b>Сервисы:</b>");
			msg.Append(srvLines);

			if (snap.PostgresInstances.Any())
			{
				msg.AppendLine();
				msg.AppendLine("<b>Render Postgres:</b>");
				foreach (var pg in snap.PostgresInstances)
				{
					string expText = pg.ExpiresAtUtc.HasValue
						? $"⏳ Истекает: <b>{pg.ExpiresAtUtc.Value:dd.MM.yyyy}</b> (ост. {(pg.ExpiresAtUtc.Value - DateTime.UtcNow).TotalDays:F0} дн.)"
						: "♾️ Без срока истечения";
					string expBackup = pg.LastExportAtUtc.HasValue
						? $"{pg.LastExportAtUtc.Value:dd.MM HH:mm} UTC"
						: "нет экспортов";

					msg.AppendLine($"🐘 <b>{WebUtility.HtmlEncode(pg.Name)}</b> ({pg.Plan}, PG {pg.Version}) — {pg.Status}");
					msg.AppendLine($"   └ {expText} | Макс. коннектов: {pg.MaxActiveConnections} | Export: {expBackup}");
				}
			}

			if (snap.KeyValueInstances.Any())
			{
				msg.AppendLine();
				msg.AppendLine("<b>Render Redis (Key Value):</b>");
				foreach (var kv in snap.KeyValueInstances)
				{
					msg.AppendLine($"⚡ <b>{WebUtility.HtmlEncode(kv.Name)}</b> ({kv.Plan}) — {kv.Status} | Макс. коннектов: {kv.MaxActiveConnections}");
				}
			}

			await _telegramService.SendMessageToAdmin(msg.ToString());
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "❌ [Render Stats] Ошибка сбора отчёта Render");
			try { await _telegramService.SendMessageToAdmin($"⚠️ <b>Ошибка отчёта Render:</b> <code>{WebUtility.HtmlEncode(ex.Message)}</code>"); } catch { }
		}
	}

	private static string FormatMb(double mb)
		=> mb >= 1024 ? $"{mb / 1024.0:F2} ГБ" : $"{mb:F1} МБ";

	private static string FormatBytes(long bytes)
	{
		if (bytes == 0) return "0 Б";
		string[] sizes = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
		int order = 0;
		double len = bytes;
		while (len >= 1024 && order < sizes.Length - 1)
		{
			order++;
			len /= 1024;
		}
		return $"{len:F1} {sizes[order]}";
	}

	private class TableStatItem
	{
		public string TableName { get; set; } = string.Empty;
		public long RowCount { get; set; }
		public long TotalBytes { get; set; }
		public long TableBytes { get; set; }
		public long IndexBytes { get; set; }
	}
}