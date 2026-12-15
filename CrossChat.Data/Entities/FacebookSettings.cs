using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CrossChat.Data.Entities
{
	public class FacebookSettings
	{
		[Key]
		public int Id { get; set; }

		[ForeignKey("User")]

		public int UserId { get; set; }
		public User User { get; set; } = null!;

		public string? PageId { get; set; }           // ID самой страницы Facebook
		public string? PageAccessToken { get; set; }    // Токен именно СТРАНИЦЫ (не юзера)
		public string? PageName { get; set; }
		public string? ProfilePictureUrl { get; set; }

		public bool IsActive { get; set; } = false;
		public string SystemPrompt { get; set; } = "Ты ассистент на странице Facebook. Отвечай вежливо.";

		public DateTime? TokenExpiresAt { get; set; } // Для страниц они часто бессрочные, но лучше хранить

		public int ProfileId { get; set; }
		public Profile Profile { get; set; } = null!;

		// ID привязанного Instagram Business аккаунта (определяется автоматически)
		[MaxLength(100)]
		public string? LinkedInstagramBusinessId { get; set; }

		// === ЕЖЕДНЕВНЫЕ СТОРИС FACEBOOK ===
		public bool IsDailyStoriesEnabled { get; set; } = false;

		[MaxLength(5)]
		public string DailyStoryTime { get; set; } = "12:00";

		public DateTime? LastDailyStoryDate { get; set; }

		public string? UsedMediaIdsJson { get; set; } = "[]";

		public bool IsStoryOverlayTextEnabled { get; set; } = false;

		// Храним без ограничения длины (text) под большие списки фраз
		public string? StoryOverlayText { get; set; } = "Больше интересного по ссылке в описании!\nСсылка на Telegram в шапке профиля 👆";

		// === НАСТРОЙКИ АВТООТВЕТОВ НА КОММЕНТАРИИ ===
		public bool IsCommentsEnabled { get; set; } = true;

		// 1 = Только ИИ, 2 = Только шаблоны (дефолт), 3 = Комбинированный
		public int CommentReplyMode { get; set; } = 2;

		// Шаблоны со Spintax
		public string? CommentTemplates { get; set; } = "{Спасибо|Благодарю|Пасиб} за {отклик|комментарий}! ❤️\nРады видеть вас на нашей странице! ✨\n{Заглядывайте|Заходите} почаще 😊";

		// Промпт для ИИ
		public string CommentPrompt { get; set; } = "Ты ассистент на странице Facebook. Отвечай на комментарии дружелюбно, вежливо и лаконично.";

		// === НАСТРОЙКИ АВТООТВЕТОВ В ЛС (MESSENGER) ===
		public bool IsDirectEnabled { get; set; } = true;

		// 1 = Только ИИ, 2 = Только шаблоны (дефолт), 3 = Комбинированный
		public int DirectReplyMode { get; set; } = 2;

		// Шаблоны ответов для личных сообщений (со Spintax)
		public string? DirectTemplates { get; set; } = "{Здравствуйте|Привет}! 😊 Чем могу {помочь|быть полезна}?\n{Спасибо|Благодарю} за сообщение! ✨";

		// Лимит ответов бота одному собеседнику за 24 часа
		public int MaxAnswerMessagesCount { get; set; } = 100;

		// Промпт для красивого прощания ИИ при достижении суточного лимита
		public string? DailyLimitPrompt { get; set; } = "Это твой последний ответ на сегодня, так как дневной лимит сообщений исчерпан. Обязательно ответь на вопрос собеседника, но в конце мягко и естественно попрощайся до завтра в своем стиле (например: убегаешь по делам / на съемку / спать). Будь краткой и теплой. Отвечай строго на языке собеседника!";

		// Ставить официальную метку ИИ (is_ai_generated=true) при публикации видео Reels
		public bool IsAiLabelEnabled { get; set; } = false;
	}
}
