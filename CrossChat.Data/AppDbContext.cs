using CrossChat.Data.Entities;
using CrossChat.Data.Entities.Inbox;
using CrossChat.Data.Entities.Posting;
using Microsoft.EntityFrameworkCore;

namespace CrossChat.Data
{
	public class AppDbContext : DbContext
	{
		public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

		public DbSet<User> Users { get; set; }
		public DbSet<InstagramSettings> InstagramSettings { get; set; }
		public DbSet<FacebookSettings> FacebookSettings { get; set; }
		public DbSet<TelegramSettings> TelegramSettings { get; set; }
		public DbSet<TelegramUserBotSettings> TelegramUsersBotSettings { get; set; }
		public DbSet<TelegramChannelSettings> TelegramChannelSettings { get; set; }
		public DbSet<ThreadsSettings> ThreadsSettings { get; set; }
		public DbSet<BlueSkySettings> BlueSkySettings { get; set; }
		public DbSet<XSettings> XSettings { get; set; }
		public DbSet<InstagramBotCustomer> InstagramBotCustomers { get; set; }
		public DbSet<BotResponseLog> BotResponseLogs { get; set; }
		public DbSet<Profile> Profile { get; set; }

		public DbSet<PostEntity> Posts { get; set; }
		public DbSet<PostMediaEntity> PostMedia { get; set; }
		public DbSet<NetworkStateEntity> NetworkStates { get; set; }

		public DbSet<ReviewEntity> Reviews { get; set; }

		public DbSet<TrackedHashtag> TrackedHashtags { get; set; }
		public DbSet<ViralPost> ViralPosts { get; set; }

		public DbSet<SavedLocation> SavedLocations { get; set; }

		public DbSet<YouTubeSettings> YouTubeSettings { get; set; }

		public DbSet<InboxConversation> InboxConversations { get; set; }
		public DbSet<InboxMessage> InboxMessages { get; set; }

		public DbSet<BioPage> BioPages { get; set; }
		public DbSet<BioLinkItem> BioLinkItems { get; set; }

		public DbSet<BioPageEvent> BioPageEvents { get; set; }

		public DbSet<ProfileVoiceSetting> ProfileVoiceSettings { get; set; }

		public DbSet<InstagramMediaCategory> InstagramMediaCategories { get; set; }
		public DbSet<InstagramMediaItem> InstagramMediaItems { get; set; }
		public DbSet<InstagramCustomerSentMedia> InstagramCustomerSentMedias { get; set; }

		public DbSet<TelegramChannelMediaCategory> TelegramChannelMediaCategories { get; set; }
		public DbSet<TelegramChannelMediaItem> TelegramChannelMediaItems { get; set; }
		public DbSet<TelegramChannelSentMedia> TelegramChannelSentMedias { get; set; }

		public DbSet<TelegramSecretarySettings> TelegramSecretarySettings { get; set; }

		protected override void OnModelCreating(ModelBuilder modelBuilder)
		{
			base.OnModelCreating(modelBuilder);

			// Ускоряем поиск при входе
			modelBuilder.Entity<User>().HasIndex(u => u.GoogleId).IsUnique();
			modelBuilder.Entity<User>().HasIndex(u => u.Email).IsUnique();

			// Ускоряем поиск диалога конкретного клиента в соцсети
			modelBuilder.Entity<InboxConversation>()
				.HasIndex(c => new { c.NetworkType, c.BotId, c.ExternalUserId });

			// Ускоряем фильтрацию по профилю
			modelBuilder.Entity<InboxConversation>()
				.HasIndex(c => c.ProfileId);

			// Защита от дублей сообщений
			modelBuilder.Entity<InboxMessage>()
				.HasIndex(m => m.ExternalMessageId);

			// Уникальный slug для коротких ссылок (crosschat.ru/slug)
			modelBuilder.Entity<BioPage>()
				.HasIndex(b => b.Slug)
				.IsUnique();

			modelBuilder.Entity<BioPageEvent>()
				.HasIndex(e => new { e.BioPageId, e.CreatedAtUtc });

			// Гарантия, что у одного профиля строго одни настройки голоса
			modelBuilder.Entity<ProfileVoiceSetting>()
				.HasIndex(v => v.ProfileId)
				.IsUnique();

			// Индекс для быстрого выбора медиа по боту и уникальная защита от повторной отправки одного файла клиенту
			modelBuilder.Entity<InstagramMediaItem>()
				.HasIndex(m => new { m.InstagramSettingsId, m.CategoryId });

			modelBuilder.Entity<InstagramCustomerSentMedia>()
				.HasIndex(s => new { s.CustomerId, s.MediaItemId })
				.IsUnique();

			modelBuilder.Entity<TelegramChannelMediaItem>()
				.HasIndex(m => new { m.TelegramChannelSettingsId, m.CategoryId });

			modelBuilder.Entity<TelegramChannelSentMedia>()
				.HasIndex(s => new { s.ConversationId, s.MediaItemId })
				.IsUnique();
		}
	}
}