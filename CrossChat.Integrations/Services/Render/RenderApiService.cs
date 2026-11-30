using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using CrossChat.Integrations.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CrossChat.Integrations.Services.Render;

public class RenderApiService : IRenderApiService
{
	private readonly HttpClient _httpClient;
	private readonly ILogger<RenderApiService> _logger;
	private readonly string? _apiKey;

	public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKey);

	public RenderApiService(HttpClient httpClient, IConfiguration config, ILogger<RenderApiService> logger)
	{
		_httpClient = httpClient;
		_logger = logger;
		_apiKey = config["RENDER_API_KEY"] ?? Environment.GetEnvironmentVariable("RENDER_API_KEY");
	}

	public async Task<RenderWeeklySnapshot> CollectWeeklySnapshotAsync(DateTime? lastBandwidthSyncUtc, CancellationToken ct = default)
	{
		var snapshot = new RenderWeeklySnapshot { CollectedAtUtc = DateTime.UtcNow };
		if (!IsConfigured) return snapshot;

		var now = snapshot.CollectedAtUtc;
		var weekAgo = now.AddDays(-7);
		var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);

		// Для дельты трафика берём максимум между прошлым запуском, началом месяца и 7 днями назад (лимит Hobby)
		var deltaStart = lastBandwidthSyncUtc.HasValue && lastBandwidthSyncUtc.Value > monthStart
			? lastBandwidthSyncUtc.Value
			: monthStart;
		if (deltaStart < weekAgo) deltaStart = weekAgo;

		// 1. Список сервисов
		var servicesJson = await GetJsonAsync("services?limit=50", ct);
		if (servicesJson != null)
		{
			foreach (var item in servicesJson.RootElement.EnumerateArray())
			{
				if (!item.TryGetProperty("service", out var srv)) continue;

				var info = new RenderServiceSnapshot
				{
					Id = srv.GetStr("id"),
					Name = srv.GetStr("name"),
					Type = srv.GetStr("type"),
					Suspended = srv.GetStr("suspended") == "suspended",
					Plan = srv.TryGetProperty("serviceDetails", out var det) ? det.GetStr("plan") : ""
				};

				// Последний деплой
				var deploysDoc = await GetJsonAsync($"services/{info.Id}/deploys?limit=1", ct);
				if (deploysDoc != null && deploysDoc.RootElement.GetArrayLength() > 0)
				{
					var dep = deploysDoc.RootElement[0];
					if (dep.TryGetProperty("deploy", out var dObj))
					{
						info.LastDeployStatus = dObj.GetStr("status");
						info.LastDeployAtUtc = dObj.GetDateOrNull("finishedAt") ?? dObj.GetDateOrNull("createdAt");
					}
					deploysDoc.Dispose();
				}

				// События/сбои за последние 7 дней
				var eventsUrl = $"services/{info.Id}/events?startTime={Iso(weekAgo)}&endTime={Iso(now)}&limit=100";
				var eventsDoc = await GetJsonAsync(eventsUrl, ct);
				if (eventsDoc != null)
				{
					foreach (var evWrap in eventsDoc.RootElement.EnumerateArray())
					{
						if (!evWrap.TryGetProperty("event", out var ev)) continue;
						string evType = ev.GetStr("type");
						switch (evType)
						{
							case "server_failed":
							case "server_hardware_failure":
								info.FailuresCount++;
								break;
							case "server_restarted":
								info.RestartsCount++;
								break;
							case "deploy_ended":
								info.DeploysCount++;
								if (ev.TryGetProperty("details", out var dDet) && dDet.GetStr("deployStatus") == "failed")
									info.FailedDeploysCount++;
								break;
							case "pipeline_minutes_exhausted":
								info.PipelineExhausted = true;
								break;
						}
					}
					eventsDoc.Dispose();
				}

				// Трафик за 7 дней (и дельта с последнего чека)
				info.Bandwidth7dMb = await GetSummedMetricMbAsync($"metrics/bandwidth?resource={info.Id}&startTime={Iso(weekAgo)}&endTime={Iso(now)}", ct);
				info.BandwidthDeltaMb = deltaStart < now.AddMinutes(-1)
					? await GetSummedMetricMbAsync($"metrics/bandwidth?resource={info.Id}&startTime={Iso(deltaStart)}&endTime={Iso(now)}", ct)
					: 0;

				// Пик RAM и лимит RAM за 7 дней (шаг 1 час)
				info.PeakMemoryMb = await GetMaxMetricMbAsync($"metrics/memory?resource={info.Id}&startTime={Iso(weekAgo)}&endTime={Iso(now)}&resolutionSeconds=3600", ct);
				info.MemoryLimitMb = await GetMaxMetricMbAsync($"metrics/memory-limit?resource={info.Id}&startTime={Iso(weekAgo)}&endTime={Iso(now)}&resolutionSeconds=3600", ct);

				// Пик CPU за 7 дней
				info.PeakCpu = await GetMaxRawMetricAsync($"metrics/cpu?resource={info.Id}&startTime={Iso(weekAgo)}&endTime={Iso(now)}&resolutionSeconds=3600", ct);
				info.CpuLimit = await GetMaxRawMetricAsync($"metrics/cpu-limit?resource={info.Id}&startTime={Iso(weekAgo)}&endTime={Iso(now)}&resolutionSeconds=3600", ct);

				snapshot.Services.Add(info);
			}
			servicesJson.Dispose();
		}

		// 2. Render Postgres инстансы
		var pgDoc = await GetJsonAsync("postgres?limit=20", ct);
		if (pgDoc != null)
		{
			foreach (var item in pgDoc.RootElement.EnumerateArray())
			{
				if (!item.TryGetProperty("postgres", out var pg)) continue;

				var pgInfo = new RenderPostgresSnapshot
				{
					Id = pg.GetStr("id"),
					Name = pg.GetStr("name"),
					Plan = pg.GetStr("plan"),
					Status = pg.GetStr("status"),
					Version = pg.GetStr("version"),
					DiskCapacityGb = pg.TryGetProperty("diskSizeGB", out var ds) && ds.ValueKind == JsonValueKind.Number ? ds.GetInt32() : null,
					CreatedAtUtc = pg.GetDateOrNull("createdAt"),
					ExpiresAtUtc = pg.GetDateOrNull("expiresAt")
				};

				// Последний логический export/бэкап на Render
				var expDoc = await GetJsonAsync($"postgres/{pgInfo.Id}/export", ct);
				if (expDoc != null && expDoc.RootElement.GetArrayLength() > 0)
				{
					pgInfo.LastExportAtUtc = expDoc.RootElement[0].GetDateOrNull("createdAt");
					expDoc.Dispose();
				}

				// Активные подключения за последние 24ч
				pgInfo.MaxActiveConnections = (int)Math.Round(await GetMaxRawMetricAsync(
					$"metrics/active-connections?resource={pgInfo.Id}&startTime={Iso(now.AddDays(-1))}&endTime={Iso(now)}&resolutionSeconds=3600", ct));

				snapshot.PostgresInstances.Add(pgInfo);
			}
			pgDoc.Dispose();
		}

		// 3. Render Key Value (Redis) инстансы
		var kvDoc = await GetJsonAsync("key-value?limit=20", ct);
		if (kvDoc != null)
		{
			foreach (var item in kvDoc.RootElement.EnumerateArray())
			{
				if (!item.TryGetProperty("keyValue", out var kv)) continue;

				var kvInfo = new RenderKeyValueSnapshot
				{
					Id = kv.GetStr("id"),
					Name = kv.GetStr("name"),
					Plan = kv.GetStr("plan"),
					Status = kv.GetStr("status"),
					Version = kv.GetStr("version")
				};

				kvInfo.MaxActiveConnections = (int)Math.Round(await GetMaxRawMetricAsync(
					$"metrics/active-connections?resource={kvInfo.Id}&startTime={Iso(now.AddDays(-1))}&endTime={Iso(now)}&resolutionSeconds=3600", ct));

				snapshot.KeyValueInstances.Add(kvInfo);
			}
			kvDoc.Dispose();
		}

		return snapshot;
	}

	private async Task<JsonDocument?> GetJsonAsync(string relativeUrl, CancellationToken ct)
	{
		try
		{
			using var req = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
			req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
			req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

			using var resp = await _httpClient.SendAsync(req, ct);
			if (!resp.IsSuccessStatusCode)
			{
				var err = await resp.Content.ReadAsStringAsync(ct);
				_logger.LogWarning("[Render API] {Url} -> {Code}: {Err}", relativeUrl, (int)resp.StatusCode, err);
				return null;
			}

			var stream = await resp.Content.ReadAsStreamAsync(ct);
			return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "[Render API] Ошибка запроса {Url}", relativeUrl);
			return null;
		}
	}

	private async Task<double> GetSummedMetricMbAsync(string url, CancellationToken ct)
	{
		using var doc = await GetJsonAsync(url, ct);
		if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return 0;

		double totalMb = 0;
		foreach (var series in doc.RootElement.EnumerateArray())
		{
			string unit = series.GetStr("unit");
			if (!series.TryGetProperty("values", out var vals)) continue;

			double sum = 0;
			foreach (var v in vals.EnumerateArray())
			{
				if (v.TryGetProperty("value", out var vp) && vp.ValueKind == JsonValueKind.Number)
					sum += vp.GetDouble();
			}
			totalMb += ConvertToMb(sum, unit);
		}
		return totalMb;
	}

	private async Task<double> GetMaxMetricMbAsync(string url, CancellationToken ct)
	{
		using var doc = await GetJsonAsync(url, ct);
		if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return 0;

		double maxMb = 0;
		foreach (var series in doc.RootElement.EnumerateArray())
		{
			string unit = series.GetStr("unit");
			if (!series.TryGetProperty("values", out var vals)) continue;

			foreach (var v in vals.EnumerateArray())
			{
				if (v.TryGetProperty("value", out var vp) && vp.ValueKind == JsonValueKind.Number)
				{
					double mb = ConvertToMb(vp.GetDouble(), unit);
					if (mb > maxMb) maxMb = mb;
				}
			}
		}
		return maxMb;
	}

	private async Task<double> GetMaxRawMetricAsync(string url, CancellationToken ct)
	{
		using var doc = await GetJsonAsync(url, ct);
		if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return 0;

		double maxVal = 0;
		foreach (var series in doc.RootElement.EnumerateArray())
		{
			if (!series.TryGetProperty("values", out var vals)) continue;
			foreach (var v in vals.EnumerateArray())
			{
				if (v.TryGetProperty("value", out var vp) && vp.ValueKind == JsonValueKind.Number)
				{
					double val = vp.GetDouble();
					if (val > maxVal) maxVal = val;
				}
			}
		}
		return maxVal;
	}

	private static double ConvertToMb(double value, string unit)
	{
		return unit.Trim().ToLowerInvariant() switch
		{
			"b" or "bytes" or "byte" => value / (1024.0 * 1024.0),
			"kb" or "kib" => value / 1024.0,
			"gb" or "gib" => value * 1024.0,
			"tb" or "tib" => value * 1024.0 * 1024.0,
			_ => value // "mb" / "mib" или по умолчанию
		};
	}

	private static string Iso(DateTime dt) => dt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}

internal static class RenderJsonExtensions
{
	public static string GetStr(this JsonElement el, string prop)
		=> el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "") : "";

	public static DateTime? GetDateOrNull(this JsonElement el, string prop)
	{
		if (el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String &&
			DateTime.TryParse(p.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt))
		{
			return dt;
		}
		return null;
	}
}

public class RenderWeeklySnapshot
{
	public DateTime CollectedAtUtc { get; set; }
	public List<RenderServiceSnapshot> Services { get; set; } = new();
	public List<RenderPostgresSnapshot> PostgresInstances { get; set; } = new();
	public List<RenderKeyValueSnapshot> KeyValueInstances { get; set; } = new();
}

public class RenderServiceSnapshot
{
	public string Id { get; set; } = "";
	public string Name { get; set; } = "";
	public string Type { get; set; } = "";
	public string Plan { get; set; } = "";
	public bool Suspended { get; set; }
	public string LastDeployStatus { get; set; } = "";
	public DateTime? LastDeployAtUtc { get; set; }
	public double Bandwidth7dMb { get; set; }
	public double BandwidthDeltaMb { get; set; }
	public double PeakMemoryMb { get; set; }
	public double MemoryLimitMb { get; set; }
	public double PeakCpu { get; set; }
	public double CpuLimit { get; set; }
	public int FailuresCount { get; set; }
	public int RestartsCount { get; set; }
	public int DeploysCount { get; set; }
	public int FailedDeploysCount { get; set; }
	public bool PipelineExhausted { get; set; }
}

public class RenderPostgresSnapshot
{
	public string Id { get; set; } = "";
	public string Name { get; set; } = "";
	public string Plan { get; set; } = "";
	public string Status { get; set; } = "";
	public string Version { get; set; } = "";
	public int? DiskCapacityGb { get; set; }
	public DateTime? CreatedAtUtc { get; set; }
	public DateTime? ExpiresAtUtc { get; set; }
	public DateTime? LastExportAtUtc { get; set; }
	public int MaxActiveConnections { get; set; }
}

public class RenderKeyValueSnapshot
{
	public string Id { get; set; } = "";
	public string Name { get; set; } = "";
	public string Plan { get; set; } = "";
	public string Status { get; set; } = "";
	public string Version { get; set; } = "";
	public int MaxActiveConnections { get; set; }
}