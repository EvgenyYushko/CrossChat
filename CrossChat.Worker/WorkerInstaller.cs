using CrossChat.Integrations.Enums;
using CrossChat.Integrations.Interfaces;
using CrossChat.Integrations.Models.Site;
using CrossChat.Integrations.Services;
using CrossChat.Integrations.Services.Render;
using CrossChat.Integrations.Services.Telegram;
using CrossChat.Worker.Consumers.BlueSky;
using CrossChat.Worker.Consumers.Facebook.Comments;
using CrossChat.Worker.Consumers.FaceBook;
using CrossChat.Worker.Consumers.Instagram;
using CrossChat.Worker.Consumers.TelegramChat;
using CrossChat.Worker.Consumers.Threads;
using CrossChat.Worker.Consumers.YouTube;
using CrossChat.Worker.Facades;
using CrossChat.Worker.Models;
using CrossChat.Worker.Publishers;
using CrossChat.Worker.Publishers.Interfaces;
using CrossChat.Worker.Services;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Protos.GoogleGeminiService;
using Tweetinvi;

namespace CrossChat.Worker
{
	public static class WorkerInstaller
	{
		// Этот метод мы вызовем в Program.cs основного сайта
		public static void AddWorkerConsumers(this IBusRegistrationConfigurator x)
		{
			// MassTransit просканирует сборку, где лежит WebhookConsumer, 
			// и зарегистрирует все консьюмеры, которые найдет.
			x.AddConsumer<ThreadsReplyConsumer>(typeof(ThreadsReplyDefinition)); // Явная регистрация
			x.AddConsumer<ThreadsPublishConsumer>(typeof(ThreadsPublishDefinition));
			x.AddConsumer<BlueSkyReplyConsumer>(typeof(BlueSkyReplyDefinition));
			x.AddConsumer<BlueSkyCommentConsumer>(typeof(BlueSkyCommentDefinition));
			x.AddConsumer<FaceBookReplyConsumer>(typeof(FaceBookReplyDefinition));
			x.AddConsumer<FacebookCommentConsumer>(typeof(FacebookCommentDefinition));
			x.AddConsumer<FacebookWebhookConsumer>(typeof(FacebookWebhookDefinition));

			x.AddConsumer<YouTubeReplyConsumer>(typeof(YouTubeReplyDefinition));
			x.AddConsumer<YouTubePublishConsumer>(typeof(YouTubePublishDefinition));

			x.AddConsumer<TelegramGroupReactionConsumer>(typeof(TelegramGroupReactionDefinition));
			x.AddConsumer<TelegramSecretaryReplyConsumer>(typeof(TelegramSecretaryReplyDefinition));
			x.AddConsumersFromNamespaceContaining<WebhookConsumer>();

			x.AddConsumer<TelegramChannelDmReplyConsumer>(typeof(TelegramChannelDmReplyDefinition));
		}

		public static void AddWorkerServices(this IServiceCollection services, string token, SiteSettings siteSettings
			, IConfiguration configuration)
		{
			services.AddSingleton(siteSettings);

			services.AddHttpClient<IInstagramService, InstagramService>(client =>
			{
				client.BaseAddress = new Uri("https://graph.instagram.com/");
			});

			services.AddHttpClient<IThreadsService, ThreadsService>(client =>
			{
				client.BaseAddress = new Uri("https://graph.threads.net/");
			});

			services.AddSingleton<IBlueSkyService, BlueSkyService>();

			services.AddSingleton<IXService>(provider =>
			{
				var logger = provider.GetService<ILogger<XService>>();
				var options = provider.GetService<IOptions<SocialMediaSettings>>();

				var consumerKey = options.Value.XConsumerKey;
				var consumerApiSecret = options.Value.XConsumerApiSecret;
				var accessToken = options.Value.XAccessToken;
				var accessTokenSecret = options.Value.XAccessTokenSecret;

				var client = new TwitterClient(consumerKey, consumerApiSecret, accessToken, accessTokenSecret);

				return new XService(logger, client);
			});

			services.AddSingleton<IFaceBookService, FaceBookService>();
			services.AddSingleton<ITelegramUserBotService, TelegramUserBotService>();

			var channel = GrpcChannel.ForAddress("https://google-services-kdg8.onrender.com", new GrpcChannelOptions
			{
				HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler())
			});
			services.AddSingleton(new GeminiService.GeminiServiceClient(channel));

			services.AddScoped<IAiService>(provider =>
			{
				var client = provider.GetService<GeminiService.GeminiServiceClient>();
				return new AiService(client, token);
			});

			services.AddSingleton<ITelegramService, TelegramService>();

			services.AddScoped<IPostService, PostService>();

			services.AddScoped<SocialPublicationFacade>();

			services.AddKeyedScoped<ISocialPublisher, InstagramPublisher>(NetworkType.Instagram);
			services.AddKeyedScoped<ISocialPublisher, FacebookPublisher>(NetworkType.Facebook);
			services.AddKeyedScoped<ISocialPublisher, TelegramChannelPublisher>(NetworkType.TelegramChannel);
			services.AddKeyedScoped<ISocialPublisher, ThreadsPublisher>(NetworkType.Threads);
			services.AddKeyedScoped<ISocialPublisher, XPublisher>(NetworkType.X);
			services.AddKeyedScoped<ISocialPublisher, BlueSkyPublisher>(NetworkType.BlueSky);
			services.AddKeyedScoped<ISocialPublisher, YouTubePublisher>(NetworkType.YouTube);

			services.AddScoped<TrendRadarService>();
			services.AddSingleton<IBlueSkyTokenManager, BlueSkyTokenManager>();

			services.AddHttpClient<IGeminiDecisionService, GeminiDecisionService>(client =>
			{
				client.BaseAddress = new Uri("https://generativelanguage.googleapis.com/");
				// Общий таймаут ставим с запасом на 2 попытки; реальный таймаут на 1 попытку (6 сек) контролируем внутри сервиса
				client.Timeout = TimeSpan.FromSeconds(20);
			})
			.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
			{
				// Закрываем простаивающие соединения через 15 сек, пока их молча не обрубил NAT Render или балансировщик Google
				PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
				// Принудительно обновляем соединения каждые 2 минуты
				PooledConnectionLifetime = TimeSpan.FromMinutes(2),
				// Не ждём бесконечно на установке TCP/TLS-соединения
				ConnectTimeout = TimeSpan.FromSeconds(5)
			});

			services.AddHttpClient<IRenderApiService, RenderApiService>(client =>
			{
				client.BaseAddress = new Uri("https://api.render.com/v1/");
				client.Timeout = TimeSpan.FromSeconds(20);
			});
		}
	}
}
