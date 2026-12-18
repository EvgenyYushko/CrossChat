namespace CrossChat.Worker.Contracts
{
	public class TelegramChannelDmReplyCommand
	{
		public int ChannelSettingsId { get; set; }
		public long DirectChatId { get; set; }
		public long TopicId { get; set; }
		public long SenderUserId { get; set; }
		public string SenderName { get; set; } = string.Empty;
		public int TriggerMessageId { get; set; }
	}
}