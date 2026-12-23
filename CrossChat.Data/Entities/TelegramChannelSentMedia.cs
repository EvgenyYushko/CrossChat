using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using CrossChat.Data.Entities.Inbox;

namespace CrossChat.Data.Entities;

[Table("TelegramChannelSentMedias")]
public class TelegramChannelSentMedia
{
	[Key]
	public int Id { get; set; }

	public int ConversationId { get; set; }
	[ForeignKey(nameof(ConversationId))]
	public virtual InboxConversation Conversation { get; set; } = null!;

	public int MediaItemId { get; set; }
	[ForeignKey(nameof(MediaItemId))]
	public virtual TelegramChannelMediaItem MediaItem { get; set; } = null!;

	public DateTime SentAtUtc { get; set; } = DateTime.UtcNow;
}