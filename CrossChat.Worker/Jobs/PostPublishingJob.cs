using CrossChat.Data;
using CrossChat.Integrations.Enums;
using CrossChat.Integrations.Interfaces;
using CrossChat.Worker.Facades;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;
using StackExchange.Redis;
using static CrossChat.Worker.Helpers.TimeZoneHelper;

namespace CrossChat.Worker.Jobs
{
	[DisallowConcurrentExecution]
	public class PostPublishingJob : IJob
	{
		private readonly ILogger<PostPublishingJob> _logger;
		private readonly IHostEnvironment _env;
		private readonly IServiceScopeFactory _scopeFactory;

		public PostPublishingJob(
			IServiceScopeFactory scopeFactory,
			ILogger<PostPublishingJob> logger,
			IHostEnvironment env)
		{
			_scopeFactory = scopeFactory;
			_logger = logger;
			_env = env;
		}

		public async Task Execute(IJobExecutionContext context)
		{
			if (_env.IsDevelopment())
			{
				return;
			}

			var now = DateTimeNow;
			List<int> pendingStateIds;

			using (var scope = _scopeFactory.CreateScope())
			{
				var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

				// === ЗАЩИТА ОТ ЗАЛПОВОГО СПАМА (СЕРВЕР БЫЛ ВЫКЛЮЧЕН) ===
				var maxAllowedDelay = TimeSpan.FromHours(24);
				var expiredThreshold = now - maxAllowedDelay;

				var expiredStates = await db.NetworkStates
					.Include(ns => ns.Post)
					.Where(ns => ns.Status == (int)SocialStatus.Pending && ns.Post.ShowDate < expiredThreshold)
					.ToListAsync();

				if (expiredStates.Any())
				{
					foreach (var exp in expiredStates)
					{
						exp.Status = (int)SocialStatus.Error;
						_logger.LogWarning("⚠️ Пост {PostId} просрочен (дата: {Date}). Публикация отменена во избежание спам-бана.",
							exp.PostId, exp.Post.ShowDate);
					}
					await db.SaveChangesAsync();
				}

				// Берем только АКТУАЛЬНЫЕ посты в строгом порядке времени
				pendingStateIds = await db.NetworkStates
					.Where(ns => ns.Status == (int)SocialStatus.Pending &&
								 ns.Post.ShowDate <= now &&
								 ns.Post.ShowDate >= expiredThreshold)
					.OrderBy(ns => ns.Post.ShowDate)
					.ThenBy(ns => ns.Id)
					.Select(ns => ns.Id)
					.ToListAsync();
			}

			if (!pendingStateIds.Any()) return;

			_logger.LogInformation("Найдено {Count} публикаций для отправки.", pendingStateIds.Count);

			// СТРОГО ПО ОЧЕРЕДИ (MaxDegreeOfParallelism = 1): защищает RAM Render от 4x FFmpeg и 4x видео в памяти!
			await Parallel.ForEachAsync(pendingStateIds, new ParallelOptions { MaxDegreeOfParallelism = 1 }, async (stateId, ct) =>
			{
				using var scope = _scopeFactory.CreateScope();
				var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
				var publisher = scope.ServiceProvider.GetRequiredService<SocialPublicationFacade>();
				var postService = scope.ServiceProvider.GetRequiredService<IPostService>();
				var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

				var state = await db.NetworkStates
					.Include(ns => ns.Post)
					.ThenInclude(p => p.Media)
					.FirstOrDefaultAsync(ns => ns.Id == stateId, ct);

				if (state == null || state.Status != (int)SocialStatus.Pending) return;

				string attemptKey = $"post_publish_attempts:{state.Id}";

				try
				{
					// ЗАЩИТА ОТ БЕСКОНЕЧНОГО ЦИКЛА OOM-РЕСТАРТОВ:
					long attempts = await redis.StringIncrementAsync(attemptKey);
					if (attempts == 1)
					{
						await redis.KeyExpireAsync(attemptKey, TimeSpan.FromHours(1));
					}

					if (attempts > 2)
					{
						_logger.LogError("🛑 [Crash Guard] Публикация {StateId} (Post {PostId}, сеть {Net}) падала {Attempts} раз(а). Помечаем Error, чтобы не валить сервер.",
							state.Id, state.PostId, state.NetworkType, attempts);
						state.Status = (int)SocialStatus.Error;
						postService.InvalidateCache(state.PostId);
						return;
					}

					_logger.LogInformation("Запуск публикации поста {PostId} в сеть {NetType} (BotId: {BotId})",
						state.PostId, state.NetworkType, state.BotId);

					await publisher.PublishToSocialNetworkAsync(state);

					state.Status = (int)SocialStatus.Published;
					await redis.KeyDeleteAsync(attemptKey);
					postService.InvalidateCache(state.PostId);
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "Ошибка при публикации поста {PostId} в сеть {NetType}", state.PostId, state.NetworkType);
					state.Status = (int)SocialStatus.Error;
					await redis.KeyDeleteAsync(attemptKey);
					postService.InvalidateCache(state.PostId);
				}
				finally
				{
					await db.SaveChangesAsync(ct);
				}
			});
		}
	}
}