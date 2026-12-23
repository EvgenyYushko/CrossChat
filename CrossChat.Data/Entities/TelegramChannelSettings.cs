using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CrossChat.Data.Entities
{
	[Table("TelegramChannelSettings")]
	public class TelegramChannelSettings
	{
		[Key]
		public int Id { get; set; }

		[ForeignKey("User")]
		public int UserId { get; set; }
		public User User { get; set; } = null!;

		public long ChannelId { get; set; }         // ID канала в Telegram (например, -100123456789)
		public string ChannelTitle { get; set; } = string.Empty; // Название канала
		public string? ChannelUsername { get; set; } // @channel_name (если публичный)
		public string? ProfilePictureUrl { get; set; }

		public bool IsActive { get; set; } = true;

		public int ProfileId { get; set; }
		public Profile Profile { get; set; } = null!;

		// Автоматически одобрять заявки на вступление в канал
		public bool AutoApproveJoinRequests { get; set; } = false;

		// Уведомлять админа в Telegram о новом принятом подписчике
		public bool NotifyOnJoinRequests { get; set; } = true;

		// Уведомлять админа в Telegram, когда подписчик покинул канал
		public bool NotifyOnMemberLeft { get; set; } = false;

		// true = Группа / Супергруппа (например, чат комментариев канала); false = Канал
		public bool IsGroup { get; set; } = false;

		// Автоматически ставить реакцию на сообщения участников группы
		public bool AutoReactToMessages { get; set; } = true;

		// Эмодзи для реакций (можно одно "👍", или несколько подряд "👍❤️🔥" — выберет случайную)
		[MaxLength(100)]
		public string AllowedReactions { get; set; } = "👍";

		// Удалять системные уведомления (смена фото/названия, вход/выход участников, закреп и т.д.)
		public bool DeleteServiceMessages { get; set; } = false;

		// Автоответы ИИ в «Сообщения каналу» (Channel Direct Messages)
		public bool IsDirectMessagesEnabled { get; set; } = false;

		// Промпт для ответов ИИ от имени канала в ЛС
		public string DirectMessagesPrompt { get; set; } = "Ты ассистент Telegram-канала. Отвечай живо, дружелюбно и кратко на языке собеседника.";

		// Автоматически определяемый ID супергруппы прямых сообщений канала
		public long? DirectMessagesChatId { get; set; }

		// Этапный промпт №2 (включается после достижения порога сообщений)
		public string? DirectMessagesPromptStage2 { get; set; }
		public int DirectMessagesStage2After { get; set; } = 10;

		// Этапный промпт №3 (включается после достижения порога сообщений)
		public string? DirectMessagesPromptStage3 { get; set; }
		public int DirectMessagesStage3After { get; set; } = 20;

		// Лимит ответов бота одному собеседнику за 24 часа
		public int MaxAnswerMessagesCount { get; set; } = 10;

		// Финальный промпт при достижении суточного лимита
		public string? DailyLimitPrompt { get; set; } = "Это твой последний ответ на сегодня, так как дневной лимит сообщений исчерпан. Обязательно ответь на вопрос собеседника, но в конце мягко и естественно попрощайся до завтра в своем стиле. Будь краткой и теплой. Отвечай строго на языке собеседника!";

		// === УМНАЯ МЕДИАТЕКА И АНАЛИЗ ВХОДЯЩИХ МЕДИА В ЛС КАНАЛА ===
		public bool IsAutoMediaEnabled { get; set; } = false;
		public bool ProcessPhotos { get; set; } = false;
		public bool ProcessVideos { get; set; } = false;
		public bool ProcessAudios { get; set; } = false;

		public ICollection<TelegramChannelMediaCategory> MediaCategories { get; set; } = new List<TelegramChannelMediaCategory>();
	}
}
