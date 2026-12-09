using System.Net.Sockets;
using System.Text;
using CrossChat.Integrations.Helpers;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WTelegram;

namespace CrossChat.Integrations.Services.Telegram;

public class TelegramUserBotService : ITelegramUserBotService
{
	public const string TELEGRAM_API_ID = "TELEGRAM_API_ID";
	public const string TELEGRAM_API_HASH = "TELEGRAM_API_HASH";

	private readonly ILogger<TelegramUserBotService> _logger;
	private readonly int ApiId;
	private readonly string ApiHash;
	private readonly IHostEnvironment _env;

	public TelegramUserBotService(ILogger<TelegramUserBotService> logger, IConfiguration configuration, IHostEnvironment env)
	{
		_logger = logger;
		var apiId = configuration[TELEGRAM_API_ID] ?? Environment.GetEnvironmentVariable(TELEGRAM_API_ID);
		ApiId = int.Parse(apiId!);
		ApiHash = configuration[TELEGRAM_API_HASH] ?? Environment.GetEnvironmentVariable(TELEGRAM_API_HASH) ?? "";
		_env = env;
	}

	private static string GetSessionPath(int id) => Path.Combine(Path.GetTempPath(), $"userbot_{id}.session");

	private static string GetDcServerAddress(int dcId) => dcId switch
	{
		1 => "1>149.154.175.53:443",
		2 => "2>149.154.167.51:443",
		3 => "3>149.154.175.100:443",
		4 => "4>149.154.167.91:443",
		5 => "5>91.108.56.130:443",
		_ => "1>149.154.175.53:443"
	};

	public async Task<Client?> CreateAndConnectAsync(UserBotDto dto)
	{
		if (_env.IsDevelopment())
		{
			return null;
		}

		string path = GetSessionPath(dto.Id);
		bool hasSessionBytes = dto.SessionBytes != null && dto.SessionBytes.Length > 0;

		if (hasSessionBytes)
		{
			await File.WriteAllBytesAsync(path, dto.SessionBytes!);
		}

		var client = new Client(config => config switch
		{
			"api_id" => ApiId.ToString(),
			"api_hash" => ApiHash,
			"session_pathname" => path,
			"server_address" => !hasSessionBytes ? GetDcServerAddress(dto.DcId) : null,
			_ => null
		});

		WTelegram.Helpers.Log = (lvl, str) => _logger.LogDebug("{Level}: {Msg}", lvl, str);

		if (!string.IsNullOrWhiteSpace(dto.ProxyHost))
		{
			SetupProxy(client, dto);
		}

		if (!hasSessionBytes)
		{
			_logger.LogInformation("[UserBot {Id}] Внедрение ключа (DC {DcId})...", dto.Id, dto.DcId);
			UserBotHelper.InjectSession(client, dto.DcId, dto.AuthKey, dto.TgUserId);
		}

		await client.ConnectAsync();
		return client;
	}

	public async Task<byte[]?> GetSessionBytesAsync(int botId)
	{
		string path = GetSessionPath(botId);

		if (File.Exists(path))
		{
			byte[] sessionData = await File.ReadAllBytesAsync(path);
			try { File.Delete(path); } catch { }
			return sessionData;
		}

		return null;
	}

	private void SetupProxy(Client client, UserBotDto dto)
	{
		string pHost = dto.ProxyHost?.Trim() ?? "";
		int pPort = dto.ProxyPort ?? 443;
		string pUser = dto.ProxyUser?.Trim() ?? "";
		string pPass = dto.ProxyPass?.Trim() ?? "";

		client.TcpHandler = async (host, port) =>
		{
			var tcpClient = new TcpClient(AddressFamily.InterNetwork);
			try
			{
				await tcpClient.ConnectAsync(pHost, pPort);

				string authHeader = "";
				if (!string.IsNullOrWhiteSpace(pUser))
				{
					var auth = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{pUser}:{pPass}"));
					authHeader = $"Proxy-Authorization: Basic {auth}\r\n";
				}

				// ИСПРАВЛЕНО: туннель открывается к серверу Telegram (host:port), а не к самому прокси!
				var request = $"CONNECT {host}:{port} HTTP/1.1\r\n" +
							  $"Host: {host}:{port}\r\n" +
							  authHeader +
							  "\r\n";

				var stream = tcpClient.GetStream();
				byte[] requestBytes = Encoding.ASCII.GetBytes(request);
				await stream.WriteAsync(requestBytes, 0, requestBytes.Length);

				byte[] buffer = new byte[1024];
				int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length);
				if (bytesRead <= 0)
					throw new Exception("Proxy closed connection without response.");

				string response = Encoding.ASCII.GetString(buffer, 0, bytesRead);
				if (response.Contains("200"))
				{
					return tcpClient;
				}

				throw new Exception($"Proxy Error: {response.Split("\r\n")[0]}");
			}
			catch (Exception ex)
			{
				tcpClient.Dispose();
				_logger.LogError("[Proxy] Ошибка подключения к {TargetHost}:{TargetPort} через {ProxyHost}:{ProxyPort}. {Msg}",
					host, port, pHost, pPort, ex.Message);
				throw;
			}
		};
	}
}