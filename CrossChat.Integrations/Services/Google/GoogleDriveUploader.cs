using CrossChat.Integrations.Interfaces.Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Download;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Upload;
using File = Google.Apis.Drive.v3.Data.File;

namespace CrossChat.Integrations.Services.Google
{
	public class GoogleDriveUploader : IGoogleDriveUploader
	{
		private readonly DriveService _driveService;

		public GoogleDriveUploader(string serviceAccountJson)
		{
			var credential = GoogleCredential.FromJson(serviceAccountJson)
				.CreateScoped(DriveService.Scope.DriveFile);

			_driveService = new DriveService(new BaseClientService.Initializer
			{
				HttpClientInitializer = credential,
				ApplicationName = "CrossChat Media Storage"
			});
		}

		public async Task<string> UploadStreamAsync(
			Stream stream,
			string fileName,
			string driveFolderId,
			string? contentType = null,
			Action<long, long>? progressCallback = null,
			CancellationToken cancellationToken = default) // <-- ДОБАВЛЕН КОЛЛБЭК
		{
			var mimeType = !string.IsNullOrEmpty(contentType) ? contentType : GetMimeType(fileName);

			var fileMetadata = new File
			{
				Name = fileName,
				Parents = new[] { driveFolderId }
			};

			if (stream.CanSeek && stream.Position != 0)
			{
				stream.Position = 0;
			}

			var request = _driveService.Files.Create(fileMetadata, stream, mimeType);
			request.Fields = "id";

			// 🚀 ПОДПИСЫВАЕМСЯ НА СОБЫТИЕ РЕАЛЬНОЙ ПЕРЕДАЧИ В GOOGLE DRIVE:
			if (progressCallback != null)
			{
				long totalBytes = stream.CanSeek ? stream.Length : 0;
				request.ProgressChanged += (IUploadProgress progress) =>
				{
					if (progress.Status == UploadStatus.Uploading)
					{
						progressCallback(progress.BytesSent, totalBytes);
					}
				};
			}

			var result = await request.UploadAsync(cancellationToken);

			if (result.Status != UploadStatus.Completed)
			{
				throw new Exception("Ошибка загрузки в Google Drive: " + result.Exception?.Message);
			}

			return request.ResponseBody.Id;
		}

		public async Task DownloadFileAsync(string fileId, string localFilePath)
		{
			var request = _driveService.Files.Get(fileId);
			using var fileStream = new FileStream(localFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
			var progress = await request.DownloadAsync(fileStream);

			if (progress.Status != DownloadStatus.Completed)
			{
				throw new Exception($"Ошибка скачивания файла {fileId} с Google Drive: {progress.Exception?.Message ?? progress.Status.ToString()}");
			}
		}

		public async Task<Stream> GetFileStreamAsync(string fileId)
		{
			var request = _driveService.Files.Get(fileId);
			var memoryStream = new MemoryStream();
			var progress = await request.DownloadAsync(memoryStream);

			if (progress.Status != DownloadStatus.Completed || memoryStream.Length == 0)
			{
				memoryStream.Dispose();
				throw new Exception($"Файл {fileId} не скачан с Google Drive (возможно, удалён): {progress.Exception?.Message ?? progress.Status.ToString()}");
			}

			memoryStream.Position = 0;
			return memoryStream;
		}

		public async Task DeleteFileByIdAsync(string fileId)
		{
			if (string.IsNullOrEmpty(fileId)) return;
			try
			{
				await _driveService.Files.Delete(fileId).ExecuteAsync();
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Ошибка при удалении файла {fileId} из Google Drive: {ex.Message}");
			}
		}

		public async Task<string> UploadFileAsync(string localFilePath, string driveFolderId, bool overwrite = false)
		{
			var fileName = Path.GetFileName(localFilePath);

			if (overwrite)
			{
				await DeleteFileAcync(fileName, driveFolderId);
			}

			using var fileStream = new FileStream(localFilePath, FileMode.Open, FileAccess.Read);
			return await UploadStreamAsync(fileStream, fileName, driveFolderId, GetMimeType(localFilePath));
		}

		public async Task DeleteFileAcync(string fileName, string driveFolderId)
		{
			var existingFile = await GetFileByNameAsync(fileName, driveFolderId);
			if (existingFile != null)
			{
				await _driveService.Files.Delete(existingFile.Id).ExecuteAsync();
			}
		}

		public async Task<File> GetFileByNameAsync(string fileName, string folderId = null)
		{
			var listRequest = _driveService.Files.List();
			var escapedName = fileName.Replace("'", @"\'");
			var query = $"name = '{escapedName}' and trashed = false";

			if (!string.IsNullOrEmpty(folderId))
			{
				query += $" and '{folderId}' in parents";
			}

			listRequest.Q = query;
			listRequest.Fields = "files(id, name, mimeType, size, createdTime)";

			var result = await listRequest.ExecuteAsync();
			return result.Files.FirstOrDefault();
		}

		public async Task<IList<File>> GetAllFilesInFolderAsync(string folderId)
		{
			var allFiles = new List<File>();
			string? pageToken = null;

			try
			{
				do
				{
					var listRequest = _driveService.Files.List();
					listRequest.Q = $"'{folderId}' in parents and trashed = false";
					// Запрашиваем токен следующей страницы и метаданные
					listRequest.Fields = "nextPageToken, files(id, name, mimeType, size, createdTime, modifiedTime, webViewLink)";
					listRequest.IncludeItemsFromAllDrives = true;
					listRequest.SupportsAllDrives = true;
					listRequest.PageSize = 1000; // Берем максимум за один сетевой запрос
					listRequest.PageToken = pageToken;

					var result = await listRequest.ExecuteAsync();
					if (result.Files != null && result.Files.Any())
					{
						allFiles.AddRange(result.Files);
					}

					pageToken = result.NextPageToken; // Если файлов больше 1000, переходим к следующей пачке
				} while (!string.IsNullOrEmpty(pageToken));
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Ошибка при получении файлов папки {folderId}: {ex.Message}");
			}

			return allFiles;
		}

		private string GetMimeType(string fileName)
		{
			var extension = Path.GetExtension(fileName).ToLowerInvariant();
			return extension switch
			{
				// Фото
				".jpg" or ".jpeg" => "image/jpeg",
				".png" => "image/png",
				".webp" => "image/webp",
				".gif" => "image/gif",
				".heic" => "image/heic",

				// Видео
				".mp4" => "video/mp4",
				".mov" => "video/quicktime",
				".avi" => "video/x-msvideo",
				".mkv" => "video/x-matroska",
				".webm" => "video/webm",

				// Аудио (голосовые)
				".mp3" => "audio/mpeg",
				".ogg" or ".oga" => "audio/ogg",
				".wav" => "audio/wav",
				".m4a" => "audio/mp4",
				".aac" => "audio/aac",

				// Бэкапы
				".sql" => "application/sql",
				".gz" => "application/gzip",
				".zip" => "application/zip",

				_ => "application/octet-stream"
			};
		}
	}
}
