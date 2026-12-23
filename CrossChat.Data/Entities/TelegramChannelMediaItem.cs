using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CrossChat.Data.Entities;

[Table("TelegramChannelMediaItems")]
public class TelegramChannelMediaItem
{
	[Key]
	public int Id { get; set; }

	public int TelegramChannelSettingsId { get; set; }

	public int CategoryId { get; set; }
	[ForeignKey(nameof(CategoryId))]
	public virtual TelegramChannelMediaCategory Category { get; set; } = null!;

	[Required]
	[MaxLength(20)]
	public string MediaType { get; set; } = "image";

	[Required]
	[MaxLength(255)]
	public string GoogleDriveFileId { get; set; } = string.Empty;

	[MaxLength(255)]
	public string FileName { get; set; } = string.Empty;

	[MaxLength(100)]
	public string MimeType { get; set; } = "image/jpeg";

	public long FileSizeBytes { get; set; }

	[Column(TypeName = "text")]
	public string? ThumbnailBase64 { get; set; }

	public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

	public virtual ICollection<TelegramChannelSentMedia> SentHistory { get; set; } = new List<TelegramChannelSentMedia>();
}