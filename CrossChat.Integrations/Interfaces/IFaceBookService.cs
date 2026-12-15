using CrossChat.Integrations.Models;
using static CrossChat.Integrations.Services.FaceBookService;

namespace CrossChat.Integrations.Interfaces
{
	public interface IFaceBookService
	{
		Task<FbUser> GetMeAsync(string token);
		Task<List<FbConversation>> GetUnreadDialogsAsync(string token, string pageId);
		Task<bool> SendReplyAsync(string recipientId, string text, string token);
		Task<FbConversation> GetDialogByIdAsync(string token, string dlgId);

		// Media part
		Task<(bool Success, string? PostId)> PublishToPageAsync(string message, string acessToken, string pageIdToPublish, List<string> base64Images = null, string locationId = null);
		Task<bool> PublishStoryAsync(string base64Image, string acessToken, string pageIdToPublish);
		Task<(bool Success, string? PostId)> PublishReelAsync(
			string message,
			string base64Video,
			string acessToken,
			string pageIdToPublish,
			bool isAiGenerated = false);
		Task<string?> CreateCommentAsync(string postId, string text, string pageAccessToken);
		Task<DailyStoryResult> PublishDailyStoryAsync(FacebookDailyStoryDto dto);
		Task<bool> ReplyToCommentAsync(string commentId, string text, string pageAccessToken);
		Task<List<FbMessageItem>> GetMessagesBySenderIdAsync(string pageId, string senderId, string token, int limit = 10);
		Task SetTypingStatusAsync(string recipientId, string token);

		Task<FacebookFeedPageDto> GetPageFeedAsync(string pageId, string pageAccessToken, int limit = 12, string? after = null, string? before = null);
		Task<FacebookPostInsightsDto> GetPostInsightsAsync(string postId, string pageAccessToken);
		Task<FacebookPageInsightsDto> GetPageInsightsAsync(string pageId, string pageAccessToken);

		Task<FbUser?> GetFacebookUserProfileAsync(string psid, string pageAccessToken);
		Task<bool> SendMediaAttachmentAsync(string recipientPsid, string mediaType, string publicMediaUrl, string pageAccessToken);
		Task<bool> SendReactionAsync(string recipientPsid, string messageId, string? reactionEmoji, string pageAccessToken);
	}

	public class FbUser
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public string ProfilePicUrl { get; set; }
	}

	public class FbConversationResponse
	{
		public List<FbConversation> data { get; set; }
	}

	public class FbConversation
	{
		public string id { get; set; }
		public int unread_count { get; set; }
		public FbMessageList messages { get; set; }
	}

	public class FbMessageList
	{
		public List<FbMessage> data { get; set; }
	}

	public class FbMessage
	{
		public string id { get; set; }
		public string message { get; set; }
		public FbFrom from { get; set; }
	}

	public class FbFrom
	{
		public string id { get; set; }
		public string name { get; set; }
	}

	public class ReelStartResponse
	{
		// ID контейнера видео (Reel)
		public string video_id { get; set; }
		// Специальный URL для загрузки файла
		public string upload_url { get; set; }
	}

	public class PageToken
	{
		// Токен, который нужен для публикации
		public string access_token { get; set; }
		// ID Страницы
		public string id { get; set; }
		// Имя Страницы
		public string name { get; set; }
	}

	public class AccountsResponse
	{
		// Список страниц находится в поле "data"
		public List<PageToken> data { get; set; }
	}

	public class PublishResponse
	{
		// Ожидаемый формат ID: "pageId_postId"
		public string id { get; set; }

		// ID поста, возвращаемый API Reels после шага "finish"
		public string post_id { get; set; }
	}

	public class UploadResponse
	{
		// ID загруженной фотографии (media_fbid)
		public string id { get; set; }
	}
}
