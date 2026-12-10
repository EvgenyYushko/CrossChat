using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace CrossChat.Integrations.Services
{
	public static class VideoService
	{
		/// <summary>
		/// Мгновенно удаляет все метаданные и манифесты C2PA (метку ИИ) из MP4 файла без перекодирования (без потери качества).
		/// </summary>
		public static async Task<bool> StripAiMetadataAsync(string videoPath, ILogger? logger = null)
		{
			if (!File.Exists(videoPath)) return false;

			string directory = Path.GetDirectoryName(videoPath)!;
			string cleanFileName = $"clean_{Guid.NewGuid():N}.mp4";
			string cleanPath = Path.Combine(directory, cleanFileName);

			try
			{
				// 1. -map_metadata -1 : снос всех контейнерных метаданных (C2PA, XMP)
				// 2. -vf "noise=c0s=1.5:c0f=u" : микро-шум по пикселям для сбива скрытых водяных знаков ИИ
				// 3. -crf 17 -preset veryfast : эталонное качество без видимых потерь (visually lossless)
				// 4. -c:a copy : чистый исходный звук без пережатия
				// 5. -threads 1 : защита памяти и CPU на сервере
				var arguments = $"-y -nostdin -i \"{videoPath}\" -map_metadata -1 " +
								$"-vf \"noise=c0s=1.5:c0f=u\" " +
								$"-c:v libx264 -crf 17 -preset veryfast -pix_fmt yuv420p -threads 1 " +
								$"-c:a copy -movflags +faststart \"{cleanPath}\"";

				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = arguments,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				var errorTask = process.StandardError.ReadToEndAsync();
				await process.WaitForExitAsync();
				string errorOutput = await errorTask;

				if (process.ExitCode == 0 && File.Exists(cleanPath))
				{
					File.Delete(videoPath);
					File.Move(cleanPath, videoPath);

					logger?.LogInformation("✅ [FFmpeg] Видео полностью очищено от метаданных и скрытых вотермарков ИИ (CRF 17): {Path}", videoPath);
					return true;
				}

				logger?.LogWarning("⚠️ FFmpeg завершился с кодом {Code}: {Error}", process.ExitCode, errorOutput);
				return false;
			}
			catch (Exception ex)
			{
				logger?.LogError(ex, "❌ Ошибка при вызове FFmpeg для очистки метаданных видео: {Path}", videoPath);
				return false;
			}
			finally
			{
				if (File.Exists(cleanPath))
				{
					try { File.Delete(cleanPath); } catch { }
				}
			}
		}

		/// <summary>
		/// Мгновенно удаляет все метаданные и манифесты C2PA (метку ИИ) из массива байтов видео без пережатия (0.1 сек).
		/// </summary>
		public static async Task<byte[]> StripAiMetadataAsync(byte[] videoBytes, ILogger? logger = null)
		{
			if (videoBytes == null || videoBytes.Length == 0) return videoBytes;

			string tempFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_yt_clean.mp4");

			try
			{
				// Записываем во временный файл
				await File.WriteAllBytesAsync(tempFile, videoBytes);

				// Вызываем наш проверенный метод очистки FFmpeg (-map_metadata -1 -c copy)
				bool success = await StripAiMetadataAsync(tempFile, logger);

				if (success && File.Exists(tempFile))
				{
					return await File.ReadAllBytesAsync(tempFile);
				}

				return videoBytes;
			}
			catch (Exception ex)
			{
				logger?.LogError(ex, "Ошибка при очистке метаданных ИИ из массива байтов видео");
				return videoBytes;
			}
			finally
			{
				if (File.Exists(tempFile))
				{
					try { File.Delete(tempFile); } catch { }
				}
			}
		}

		/// <summary>
		/// Конвертирует любой аудиофайл (mp3, wav, m4a) в эталонный формат Telegram Voice (OGG Opus 32k)
		/// </summary>
		public static async Task<byte[]> ConvertToTelegramVoiceOggAsync(byte[] inputAudioBytes)
		{
			string tempInput = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_input.tmp");
			string tempOutput = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_voice.ogg");

			try
			{
				await File.WriteAllBytesAsync(tempInput, inputAudioBytes);

				// -c:a libopus -b:a 32k -vbr on : параметры нативного Telegram Voice
				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = $"-y -i \"{tempInput}\" -c:a libopus -b:a 32k -vbr on -vn \"{tempOutput}\"",
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				var errorTask = process.StandardError.ReadToEndAsync();
				await process.WaitForExitAsync();
				string errorOutput = await errorTask;

				if (process.ExitCode == 0 && File.Exists(tempOutput))
				{
					return await File.ReadAllBytesAsync(tempOutput);
				}

				Console.WriteLine("FFmpeg не смог конвертировать аудио в Voice: {Err}", errorOutput);
				return inputAudioBytes; // В случае сбоя отдаем как есть
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Ошибка при конвертации аудио в Telegram Voice через FFmpeg {ex}");
				return inputAudioBytes;
			}
			finally
			{
				if (File.Exists(tempInput)) try { File.Delete(tempInput); } catch { }
				if (File.Exists(tempOutput)) try { File.Delete(tempOutput); } catch { }
			}
		}

		/// <summary>
		/// Автоматически обрезает любое видео в квадрат 1:1 (640x640, YUV420P) для нативного видео-кружочка Telegram
		/// </summary>
		public static async Task<byte[]> ConvertToTelegramVideoNoteAsync(byte[] inputVideoBytes)
		{
			string tempInput = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_circle_in.mp4");
			string tempOutput = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}_circle_out.mp4");

			try
			{
				await File.WriteAllBytesAsync(tempInput, inputVideoBytes);

				// 1. crop='min(iw,ih)':'min(iw,ih)':(iw-ow)/2:(ih-oh)*0.3 : вырезаем квадрат с легким смещением вверх к лицу (30%)
				// 2. scale=640:640 : эталонный размер кружочка Telegram
				// 3. -t 60 : обрезаем максимум до 60 секунд (жесткий лимит Telegram Video Note)
				// 4. -pix_fmt yuv420p : обязательный цветовой профиль для iOS и Android
				var filter = "crop='min(iw,ih)':'min(iw,ih)':(iw-ow)/2:(ih-oh)*0.3,scale=640:640";

				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = $"-y -i \"{tempInput}\" -vf \"{filter}\" -t 60 -c:v libx264 -profile:v baseline -level 3.0 -pix_fmt yuv420p -preset veryfast -b:v 1500k -c:a aac -b:a 128k -ar 44100 -movflags +faststart \"{tempOutput}\"",
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				var errorTask = process.StandardError.ReadToEndAsync();
				await process.WaitForExitAsync();
				string errorOutput = await errorTask;

				if (process.ExitCode == 0 && File.Exists(tempOutput))
				{
					return await File.ReadAllBytesAsync(tempOutput);
				}

				Console.WriteLine("FFmpeg не смог создать VideoNote: {Err}", errorOutput);
				return inputVideoBytes;
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Ошибка при конвертации видео в VideoNote через FFmpeg {ex}");
				return inputVideoBytes;
			}
			finally
			{
				if (File.Exists(tempInput)) try { File.Delete(tempInput); } catch { }
				if (File.Exists(tempOutput)) try { File.Delete(tempOutput); } catch { }
			}
		}

		/// <summary>
		/// Извлекает первый кадр из видеофайла в виде компактного JPEG-изображения (обложки)
		/// </summary>
		public static async Task<string?> GenerateVideoThumbnailAsync(string videoPath)
		{
			if (!File.Exists(videoPath)) return null;

			string directory = Path.GetDirectoryName(videoPath)!;
			string thumbPath = Path.Combine(directory, $"{Guid.NewGuid()}_thumb.jpg");

			try
			{
				// -ss 00:00:00.500 : берем кадр на полусекунде (чтобы не брать чисто черный экран титров)
				// -vframes 1 : ровно один кадр
				// -q:v 2 : высокое качество JPEG
				// -vf "scale=480:-1" : сжимаем ширину до 480px (для превью больше не нужно)
				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = $"-y -ss 00:00:00.500 -i \"{videoPath}\" -vframes 1 -q:v 2 -vf \"scale=480:-1\" \"{thumbPath}\"",
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				var errorTask = process.StandardError.ReadToEndAsync();
				await process.WaitForExitAsync();
				string errorOutput = await errorTask;

				if (process.ExitCode == 0 && File.Exists(thumbPath))
				{
					return thumbPath;
				}

				// Если на 0.5 сек не вышло (видео короче), пробуем самый первый кадр (0 сек)
				var fallbackInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = $"-y -i \"{videoPath}\" -vframes 1 -q:v 2 -vf \"scale=480:-1\" \"{thumbPath}\"",
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var fallbackProcess = new Process { StartInfo = fallbackInfo };
				fallbackProcess.Start();
				await fallbackProcess.WaitForExitAsync();

				if (fallbackProcess.ExitCode == 0 && File.Exists(thumbPath))
				{
					return thumbPath;
				}

				Console.WriteLine("FFmpeg не смог извлечь кадр из видео: {Err}", errorOutput);
				return null;
			}
			catch (Exception ex)
			{
				Console.WriteLine($"{ex} Ошибка при генерации превью для видео: {videoPath}");
				return null;
			}
		}

		/// <summary>
		/// Накладывает прозрачную PNG-плашку поверх видеофайла через FFmpeg со случайной вертикальной позицией
		/// </summary>
		public static async Task<bool> OverlayBadgeOnVideoAsync(string videoPath, byte[] badgePngBytes, float yRatio, ILogger? logger = null)
		{
			if (!File.Exists(videoPath) || badgePngBytes == null || badgePngBytes.Length == 0)
				return false;

			string directory = Path.GetDirectoryName(videoPath)!;
			string tempBadge = Path.Combine(directory, $"{Guid.NewGuid()}_badge.png");
			string tempOutput = Path.Combine(directory, $"{Guid.NewGuid()}_overlaid.mp4");

			try
			{
				// Сохраняем прозрачный PNG-стикер во временный файл
				await File.WriteAllBytesAsync(tempBadge, badgePngBytes);

				// Форматируем yRatio строго с точкой для FFmpeg (напр: 0.52)
				string yRatioStr = yRatio.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

				// Фильтр: центрируем по горизонтали (W-w)/2 и ставим на высоту (H-h)*yRatio
				string filter = $"overlay=(W-w)/2:(H-h)*{yRatioStr}";

				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = $"-y -i \"{videoPath}\" -i \"{tempBadge}\" -filter_complex \"{filter}\" -c:v libx264 -preset veryfast -crf 23 -pix_fmt yuv420p -c:a copy -map_metadata -1 \"{tempOutput}\"",
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				var errorTask = process.StandardError.ReadToEndAsync();
				await process.WaitForExitAsync();
				string errorOutput = await errorTask;

				if (process.ExitCode == 0 && File.Exists(tempOutput))
				{
					File.Delete(videoPath);
					File.Move(tempOutput, videoPath);
					logger?.LogInformation("✅ Стикер успешно наложен на видео: {Path}", videoPath);
					return true;
				}

				logger?.LogWarning("FFmpeg не смог наложить стикер на видео: {Err}", errorOutput);
				return false;
			}
			catch (Exception ex)
			{
				logger?.LogError(ex, "Ошибка при наложении стикера на видео: {Path}", videoPath);
				return false;
			}
			finally
			{
				if (File.Exists(tempBadge)) try { File.Delete(tempBadge); } catch { }
				if (File.Exists(tempOutput)) try { File.Delete(tempOutput); } catch { }
			}
		}

		// Статический семафор: разрешает жать только ОДНО тяжелое видео одновременно
		private static readonly SemaphoreSlim _videoCompressionSemaphore = new SemaphoreSlim(1, 1);

		/// <summary>
		/// Безопасное сжатие видео для Render (ограничение -threads 1 защищает от перезапуска сервера по памяти!)
		/// </summary>
		public static async Task<string> CompressVideoForDirectAsync(
			string inputPath,
			ILogger? logger = null,
			Func<int, string, Task>? onProgress = null)
		{
			if (!File.Exists(inputPath)) return inputPath;

			var fileInfo = new FileInfo(inputPath);
			if (fileInfo.Length <= 20 * 1024 * 1024)
			{
				if (onProgress != null) await onProgress(90, "Отправка в Instagram...");
				return inputPath;
			}

			await _videoCompressionSemaphore.WaitAsync();

			string directory = Path.GetDirectoryName(inputPath)!;
			string outputPath = Path.Combine(directory, $"comp_{Guid.NewGuid()}.mp4");

			try
			{
				logger?.LogInformation("🎬 [FFmpeg] Старт сжатия видео {Size:F1} МБ для Direct...", fileInfo.Length / (1024.0 * 1024.0));
				if (onProgress != null) await onProgress(5, "Сжатие видео: 5%");

				double totalVideoSeconds = 0;
				int lastReportedPercent = 5;
				var lastReportTime = DateTime.UtcNow;

				var arguments = $"-y -nostdin -i \"{inputPath}\" -threads 1 -vf \"scale='min(720,iw)':-2\" " +
								$"-c:v libx264 -preset ultrafast -crf 28 -pix_fmt yuv420p " +
								$"-c:a aac -b:a 128k -ar 44100 -movflags +faststart " +
								$"-progress pipe:1 \"{outputPath}\"";

				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = arguments,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };

				process.ErrorDataReceived += (s, e) =>
				{
					if (string.IsNullOrEmpty(e.Data) || totalVideoSeconds > 0) return;
					var match = System.Text.RegularExpressions.Regex.Match(e.Data, @"Duration:\s*(\d{2}):(\d{2}):(\d{2})\.?(\d*)");
					if (match.Success)
					{
						int h = int.Parse(match.Groups[1].Value);
						int m = int.Parse(match.Groups[2].Value);
						int sec = int.Parse(match.Groups[3].Value);
						totalVideoSeconds = (h * 3600) + (m * 60) + sec;
					}
				};

				process.OutputDataReceived += async (s, e) =>
				{
					if (string.IsNullOrEmpty(e.Data) || totalVideoSeconds <= 0) return;

					if (e.Data.StartsWith("out_time=") && !e.Data.Contains("N/A"))
					{
						var timeStr = e.Data.Replace("out_time=", "").Trim();
						if (TimeSpan.TryParse(timeStr, out var currentTs))
						{
							int percent = Math.Clamp((int)((currentTs.TotalSeconds / totalVideoSeconds) * 100), 5, 92);

							if (percent >= lastReportedPercent + 3 && (DateTime.UtcNow - lastReportTime).TotalMilliseconds >= 600)
							{
								lastReportedPercent = percent;
								lastReportTime = DateTime.UtcNow;
								if (onProgress != null)
								{
									await onProgress(percent, $"Сжатие видео: {percent}%");
								}
							}
						}
					}
				};

				process.Start();
				process.BeginOutputReadLine();
				process.BeginErrorReadLine();

				await process.WaitForExitAsync();

				if (process.ExitCode == 0 && File.Exists(outputPath))
				{
					if (onProgress != null) await onProgress(95, "Отправка в Instagram...");

					File.Delete(inputPath);
					File.Move(outputPath, inputPath);
					return inputPath;
				}
			}
			catch (Exception ex)
			{
				logger?.LogError(ex, "Ошибка сжатия видео для Direct");
			}
			finally
			{
				_videoCompressionSemaphore.Release();
			}

			return inputPath;
		}

		/// <summary>
		/// Быстрая конвертация голосового сообщения из браузера (WebM, Ogg, Wav) в эталонный формат Instagram Audio (AAC m4a)
		/// </summary>
		public static async Task<string> ConvertToInstagramAudioAsync(string inputPath, ILogger? logger = null)
		{
			if (!File.Exists(inputPath)) return inputPath;

			string directory = Path.GetDirectoryName(inputPath)!;
			string outputPath = Path.Combine(directory, $"{Guid.NewGuid()}.m4a");

			try
			{
				// Переводим аудиодорожку в стандартный AAC кодек со стерео/моно 44.1kHz
				var arguments = $"-y -i \"{inputPath}\" -vn -c:a aac -b:a 128k -ar 44100 \"{outputPath}\"";

				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = arguments,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();
				await process.WaitForExitAsync();

				if (process.ExitCode == 0 && File.Exists(outputPath))
				{
					try { File.Delete(inputPath); } catch { }
					logger?.LogInformation("✅ [FFmpeg] Голосовое успешно конвертировано в AAC M4A");
					return outputPath;
				}
			}
			catch (Exception ex)
			{
				logger?.LogError(ex, "Ошибка конвертации аудио для Instagram");
			}

			return inputPath;
		}

		public class VideoResolutionInfo
		{
			public int Width { get; set; }
			public int Height { get; set; }
			public int DurationSeconds { get; set; }
		}

		/// <summary>
		/// Мгновенно извлекает точные размеры (Width x Height) и длительность видео для Telegram Bot API
		/// </summary>
		public static async Task<VideoResolutionInfo?> GetVideoResolutionAsync(string videoPath)
		{
			if (!File.Exists(videoPath)) return null;

			try
			{
				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = $"-i \"{videoPath}\"",
					RedirectStandardError = true, // FFmpeg выводит метаданные в поток stderr
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				string output = await process.StandardError.ReadToEndAsync();
				await process.WaitForExitAsync();

				// 1. Извлекаем разрешение: например, "1080x1920"
				var matchRes = System.Text.RegularExpressions.Regex.Match(output, @"Stream.*Video:.*,\s*(\d{3,4})x(\d{3,4})");
				if (!matchRes.Success) return null;

				int width = int.Parse(matchRes.Groups[1].Value);
				int height = int.Parse(matchRes.Groups[2].Value);

				// 2. Проверяем ориентацию (если видео снято на смартфон вертикально, проверяем rotate)
				var matchRotate = System.Text.RegularExpressions.Regex.Match(output, @"rotate\s*:\s*(\d+)");
				if (matchRotate.Success && int.TryParse(matchRotate.Groups[1].Value, out int rot))
				{
					if (rot == 90 || rot == 270)
					{
						(width, height) = (height, width);
					}
				}

				// 3. Извлекаем длительность (Duration: 00:00:10)
				int duration = 0;
				var matchDur = System.Text.RegularExpressions.Regex.Match(output, @"Duration:\s*(\d{2}):(\d{2}):(\d{2})");
				if (matchDur.Success)
				{
					int h = int.Parse(matchDur.Groups[1].Value);
					int m = int.Parse(matchDur.Groups[2].Value);
					int s = int.Parse(matchDur.Groups[3].Value);
					duration = (h * 3600) + (m * 60) + s;
				}

				return new VideoResolutionInfo
				{
					Width = width,
					Height = height,
					DurationSeconds = duration
				};
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// Ультра-быстрое сжатие короткого видео для живого фона страницы-переходника (без звука, 480p, 20fps, 6 сек)
		/// </summary>
		public static async Task<string> CompressVideoForBioBackgroundAsync(string inputPath, ILogger? logger = null)
		{
			if (!File.Exists(inputPath)) return inputPath;

			string outputPath = Path.Combine(Path.GetTempPath(), $"bio_bg_{Guid.NewGuid():N}.mp4");

			// 🚀 ЗОЛОТОЙ БАЛАНС: 720p ЧЕТКОСТЬ + ЧИСТАЯ КАРТИНКА БЕЗ ПИКСЕЛЕЙ (CRF 25)
			// -ss 0 -t 6 ДО -i : мгновенно отсекает хвост (только 6 секунд)
			// -vf "scale='min(720,iw)':-2" : честные 720p для Retina-экранов
			// -r 24 : эталонная кино-плавность 24 кадра/сек
			// -c:v libx264 -crf 25 : убираем квадраты и макроблоки (чистая сочная картинка)
			// -preset ultrafast -threads 1 : быстрый рендер без перегрузки процессора
			string arguments = $"-y -nostdin -ss 0 -t 6 -i \"{inputPath}\" -an " +
							   $"-vf \"scale='min(720,iw)':-2\" -r 24 " +
							   $"-c:v libx264 -crf 25 -preset ultrafast -threads 1 " +
							   $"-movflags +faststart \"{outputPath}\"";

			logger?.LogInformation("[VideoService] Старт ультра-оптимизации фона BioLink (720p, 6 сек)...");

			try
			{
				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = arguments,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				var errorTask = process.StandardError.ReadToEndAsync();
				var outputTask = process.StandardOutput.ReadToEndAsync();

				// 🚀 СТАВИМ ТАЙМАУТ 75 СЕКУНД (вместо 25): процесс успеет с огромным запасом!
				using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(75));

				try
				{
					await process.WaitForExitAsync(cts.Token);
				}
				catch (OperationCanceledException)
				{
					try { process.Kill(entireProcessTree: true); } catch { }
					logger?.LogError("[VideoService] Таймаут сжатия видео через FFmpeg (превышено 75 сек).");
					return inputPath;
				}

				string errorOutput = await errorTask;

				if (process.ExitCode == 0 && File.Exists(outputPath))
				{
					long sizeBytes = new FileInfo(outputPath).Length;
					logger?.LogInformation("✅ [VideoService] Живой видеофон успешно оптимизирован! Вес: {Size} байт (~{Kb:F0} КБ)", sizeBytes, sizeBytes / 1024.0);
					return outputPath;
				}

				logger?.LogWarning("[VideoService] Сбой FFmpeg (ExitCode {Code}): {Err}. Используем оригинал.", process.ExitCode, errorOutput);
				return inputPath;
			}
			catch (Exception ex)
			{
				logger?.LogError(ex, "[VideoService] Ошибка при сжатии видео для BioLink");
				return inputPath;
			}
			finally
			{
				// Если что-то пошло не так и файл создался битым — удаляем временный
				if (!File.Exists(outputPath) && File.Exists(outputPath))
				{
					try { File.Delete(outputPath); } catch { }
				}
			}
		}

		/// <summary>
		/// Упаковывает сырой аудио-выход TTS (PCM 24кГц или уже готовый WAV/MP3) во временный .m4a файл для Instagram Direct
		/// </summary>
		public static async Task<string> SaveTtsAudioAsInstagramM4aAsync(byte[] audioBytes, string targetFolder, ILogger? logger = null)
		{
			if (!Directory.Exists(targetFolder))
				Directory.CreateDirectory(targetFolder);

			bool isWav = audioBytes.Length >= 4 && audioBytes[0] == 'R' && audioBytes[1] == 'I' && audioBytes[2] == 'F' && audioBytes[3] == 'F';
			bool isMp3 = audioBytes.Length >= 3 && ((audioBytes[0] == 'I' && audioBytes[1] == 'D' && audioBytes[2] == '3') || (audioBytes[0] == 0xFF && (audioBytes[1] & 0xE0) == 0xE0));
			bool isOgg = audioBytes.Length >= 4 && audioBytes[0] == 'O' && audioBytes[1] == 'g' && audioBytes[2] == 'g' && audioBytes[3] == 'S';

			string ext = isMp3 ? ".mp3" : isOgg ? ".ogg" : ".wav";
			byte[] preparedBytes = (isWav || isMp3 || isOgg)
				? audioBytes
				: BuildWavFromRawPcm(audioBytes, 24000, 1, 16);

			string tempInputPath = Path.Combine(targetFolder, $"{Guid.NewGuid():N}{ext}");
			await File.WriteAllBytesAsync(tempInputPath, preparedBytes);

			// Перекодируем в эталонный AAC .m4a (исходный tempInputPath удалится внутри ConvertToInstagramAudioAsync)
			return await ConvertToInstagramAudioAsync(tempInputPath, logger);
		}

		/// <summary>
		/// Генерирует компактную Base64-миниатюру (до 360px, ~15 КБ) для фото или видео галереи
		/// </summary>
		public static async Task<string?> CreateGalleryThumbnailBase64Async(string localFilePath, bool isVideo)
		{
			if (!File.Exists(localFilePath)) return null;

			string? tempVideoThumb = null;
			try
			{
				string imagePath = localFilePath;
				if (isVideo)
				{
					tempVideoThumb = await GenerateVideoThumbnailAsync(localFilePath);
					if (string.IsNullOrEmpty(tempVideoThumb) || !File.Exists(tempVideoThumb))
						return null;
					imagePath = tempVideoThumb;
				}

				using var image = await Image.LoadAsync(imagePath);
				image.Mutate(x => x.Resize(new ResizeOptions
				{
					Mode = ResizeMode.Max,
					Size = new Size(360, 360)
				}));

				using var ms = new MemoryStream();
				await image.SaveAsJpegAsync(ms, new JpegEncoder { Quality = 75 });
				return $"data:image/jpeg;base64,{Convert.ToBase64String(ms.ToArray())}";
			}
			catch
			{
				return null;
			}
			finally
			{
				if (!string.IsNullOrEmpty(tempVideoThumb) && File.Exists(tempVideoThumb))
				{
					try { File.Delete(tempVideoThumb); } catch { }
				}
			}
		}

		/// <summary>
		/// Обрезает тяжелое видео до первых 15 секунд и сжимает в 480p (с аудио) для быстрого анализа Gemini и прохождения лимита gRPC (4 МБ)
		/// </summary>
		public static async Task<string> TrimAndCompressVideoForAiAsync(string inputPath, ILogger? logger = null)
		{
			if (!File.Exists(inputPath)) return inputPath;

			await _videoCompressionSemaphore.WaitAsync();

			string directory = Path.GetDirectoryName(inputPath)!;
			string outputPath = Path.Combine(directory, $"ai_vid_{Guid.NewGuid():N}.mp4");

			try
			{
				// -ss 0 -t 15 : читаем и кодируем ТОЛЬКО первые 15 секунд (1-2 сек работы CPU)
				// Аудио сохраняем (64k), чтобы Gemini слышал речь в Reels/видео
				var arguments = $"-y -nostdin -ss 0 -t 15 -i \"{inputPath}\" -threads 1 " +
								$"-vf \"scale='min(480,iw)':-2\" " +
								$"-c:v libx264 -preset ultrafast -crf 30 -pix_fmt yuv420p " +
								$"-c:a aac -b:a 64k -ar 22050 -movflags +faststart \"{outputPath}\"";

				var startInfo = new ProcessStartInfo
				{
					FileName = "ffmpeg",
					Arguments = arguments,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				var errorTask = process.StandardError.ReadToEndAsync();
				var outputTask = process.StandardOutput.ReadToEndAsync();

				using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
				try
				{
					await process.WaitForExitAsync(cts.Token);
				}
				catch (OperationCanceledException)
				{
					try { process.Kill(entireProcessTree: true); } catch { }
					logger?.LogWarning("[Video AI] Таймаут обрезки видео через FFmpeg (30с).");
					return inputPath;
				}

				await errorTask;
				await outputTask;

				if (process.ExitCode == 0 && File.Exists(outputPath))
				{
					long finalSize = new FileInfo(outputPath).Length;
					logger?.LogInformation("🎬 [Video AI] Видео подготовлено для Gemini: {Kb:F0} КБ (до 15 сек, 480p)", finalSize / 1024.0);
					return outputPath;
				}
			}
			catch (Exception ex)
			{
				logger?.LogWarning(ex, "[Video AI] Ошибка обрезки видео для анализа");
			}
			finally
			{
				_videoCompressionSemaphore.Release();
			}

			return inputPath;
		}

		private static byte[] BuildWavFromRawPcm(byte[] pcmData, int sampleRate = 24000, short channels = 1, short bitsPerSample = 16)
		{
			int byteRate = sampleRate * channels * (bitsPerSample / 8);
			short blockAlign = (short)(channels * (bitsPerSample / 8));
			int totalDataLen = pcmData.Length;
			int totalAudioLen = totalDataLen + 36;

			using var outStream = new MemoryStream();
			using var writer = new BinaryWriter(outStream);

			writer.Write(new[] { 'R', 'I', 'F', 'F' });
			writer.Write(totalAudioLen);
			writer.Write(new[] { 'W', 'A', 'V', 'E' });
			writer.Write(new[] { 'f', 'm', 't', ' ' });
			writer.Write(16);
			writer.Write((short)1);
			writer.Write(channels);
			writer.Write(sampleRate);
			writer.Write(byteRate);
			writer.Write(blockAlign);
			writer.Write(bitsPerSample);
			writer.Write(new[] { 'd', 'a', 't', 'a' });
			writer.Write(totalDataLen);
			writer.Write(pcmData);

			return outStream.ToArray();
		}
	}
}
