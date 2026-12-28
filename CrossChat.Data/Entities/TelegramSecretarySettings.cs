using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CrossChat.Data.Entities
{
	[Table("TelegramSecretarySettings")]
	public class TelegramSecretarySettings
	{
		[Key]
		public int Id { get; set; }

		[ForeignKey("User")]
		public int UserId { get; set; }
		public User User { get; set; } = null!;

		public int ProfileId { get; set; }
		public Profile Profile { get; set; } = null!;

		// ID бизнес-подключения от Telegram (передаётся во всех SendMessage)
		[MaxLength(255)]
		public string? BusinessConnectionId { get; set; }

		// Telegram User ID подключённого личного/купленного аккаунта
		public long TelegramUserId { get; set; }

		[MaxLength(255)]
		public string? Username { get; set; }

		[MaxLength(255)]
		public string? FullName { get; set; }

		public string? ProfilePictureUrl { get; set; }

		public bool IsActive { get; set; } = true;
		public bool CanReply { get; set; } = true;

		public string SystemPrompt { get; set; } = "Ты общаешься в личных сообщениях Telegram от своего лица. Отвечай живо, кратко и естественно на языке собеседника.";

		public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
	}
}