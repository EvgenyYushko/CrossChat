namespace CrossChat.Worker.Contracts
{
	public class TelegramSecretaryReplyCommand
	{
		public int ConversationId { get; set; }
		public int SecretarySettingsId { get; set; }
		public string BusinessConnectionId { get; set; } = string.Empty;
		public long ChatId { get; set; }
		public string SenderName { get; set; } = string.Empty;
		public int TriggerMessageId { get; set; }
	}
}