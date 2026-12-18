namespace CrossChat.Worker.Contracts
{
	public class TelegramChannelDmReplyCommand
	{
		public int ConversationId { get; set; }
		public int ChannelSettingsId { get; set; }
		public long DirectChatId { get; set; }
		public long TopicId { get; set; }
		public string SenderName { get; set; } = string.Empty;
		public int TriggerMessageId { get; set; }
	}
}