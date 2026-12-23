using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CrossChat.Data.Entities;

[Table("TelegramChannelMediaCategories")]
public class TelegramChannelMediaCategory
{
	[Key]
	public int Id { get; set; }

	public int TelegramChannelSettingsId { get; set; }
	[ForeignKey(nameof(TelegramChannelSettingsId))]
	public virtual TelegramChannelSettings TelegramChannelSettings { get; set; } = null!;

	[Required]
	[MaxLength(100)]
	public string Name { get; set; } = string.Empty;

	[MaxLength(300)]
	public string? Description { get; set; }

	public bool IsDefault { get; set; } = false;

	public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

	public virtual ICollection<TelegramChannelMediaItem> Items { get; set; } = new List<TelegramChannelMediaItem>();
}