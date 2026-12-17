using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.Processing;
public static class InstagramAspectRatioFixer
{
	private const double MIN_ASPECT_RATIO = 0.80;  // 4:5
	private const double MAX_ASPECT_RATIO = 1.91;  // 1.91:1

	// Оптимальный кроп: 45% сверху, 55% снизу
	private const double TOP_CROP_RATIO = 0.45;

	// Максимальная ширина для Instagram (лимит платформы 1080-1440px)
	private const int MAX_INSTAGRAM_WIDTH = 1440;

	/// <summary>
	/// Готовит фото (Base64 или путь на диске) к публикации в Instagram:
	/// при stripMetadata=true гарантированно удаляет EXIF/IPTC/XMP, делает 1px микро-кроп от вотермарков,
	/// правит пропорции 4:5..1.91:1 и ресайзит >1440px.
	/// Возвращает (Payload, CreatedTempFilePathOrNull).
	/// </summary>
	public static (string Payload, string? TempFileToDelete) PrepareImageForInstagram(
		string mediaInput,
		string tempFolder,
		bool stripMetadata = true)
	{
		if (IsVideoInput(mediaInput))
			return (mediaInput, null);

		bool isFileOnDisk = File.Exists(mediaInput);

		try
		{
			string prefix = "";
			byte[] imageBytes;

			if (isFileOnDisk)
			{
				imageBytes = File.ReadAllBytes(mediaInput);
			}
			else
			{
				string cleanBase64 = mediaInput;
				if (mediaInput.Contains(","))
				{
					var parts = mediaInput.Split(',');
					prefix = parts[0] + ",";
					cleanBase64 = parts[1];
				}
				imageBytes = Convert.FromBase64String(cleanBase64);
			}

			using var image = Image.Load(imageBytes);

			double currentRatio = (double)image.Width / image.Height;
			bool needsCrop = currentRatio < MIN_ASPECT_RATIO || currentRatio > MAX_ASPECT_RATIO;
			bool needsResize = image.Width > MAX_INSTAGRAM_WIDTH;

			// Если метка ИИ включена (чистить не нужно) и размеры валидные — не тратим CPU
			if (!stripMetadata && !needsCrop && !needsResize)
			{
				return (mediaInput, null);
			}

			// Обязательно до удаления EXIF, чтобы вертикальные фото не легли набок
			image.Mutate(ctx => ctx.AutoOrient());

			if (stripMetadata)
			{
				image.Metadata.ExifProfile = null;
				image.Metadata.IptcProfile = null;
				image.Metadata.XmpProfile = null;

				// Микро-кроп 1px от нейросетевых вотермарков (до проверки 4:5..1.91:1!)
				if (image.Width > 10 && image.Height > 10)
				{
					image.Mutate(ctx => ctx.Crop(new Rectangle(1, 1, image.Width - 2, image.Height - 2)));
				}
			}

			// Пересчитываем ratio после AutoOrient + микро-кропа
			currentRatio = (double)image.Width / image.Height;

			if (currentRatio < MIN_ASPECT_RATIO)
			{
				int targetHeight = (int)Math.Floor(image.Width / MIN_ASPECT_RATIO);
				int excessHeight = image.Height - targetHeight;
				int cropTop = Math.Clamp((int)Math.Round(excessHeight * TOP_CROP_RATIO), 0, excessHeight);
				image.Mutate(ctx => ctx.Crop(new Rectangle(0, cropTop, image.Width, targetHeight)));
			}
			else if (currentRatio > MAX_ASPECT_RATIO)
			{
				int targetWidth = (int)Math.Floor(image.Height * MAX_ASPECT_RATIO);
				int cropLeft = (image.Width - targetWidth) / 2;
				image.Mutate(ctx => ctx.Crop(new Rectangle(cropLeft, 0, targetWidth, image.Height)));
			}

			if (image.Width > MAX_INSTAGRAM_WIDTH)
			{
				int newWidth = MAX_INSTAGRAM_WIDTH;
				int newHeight = (int)Math.Round((double)image.Height * MAX_INSTAGRAM_WIDTH / image.Width);
				image.Mutate(ctx => ctx.Resize(newWidth, newHeight));
			}

			if (stripMetadata)
			{
				AttachNaturalPhoneExif(image);
			}

			if (isFileOnDisk)
			{
				if (!Directory.Exists(tempFolder)) Directory.CreateDirectory(tempFolder);
				string cleanPath = Path.Combine(tempFolder, $"ig_clean_{Guid.NewGuid():N}.jpg");
				image.SaveAsJpeg(cleanPath, new JpegEncoder { Quality = 98 });
				// Возвращаем новый путь, а старый файл фасада не ломаем (он нужен для сторис и удалится фасадом)
				return (cleanPath, cleanPath);
			}
			else
			{
				using var ms = new MemoryStream();
				image.SaveAsJpeg(ms, new JpegEncoder { Quality = 98 });
				return (prefix + Convert.ToBase64String(ms.ToArray()), null);
			}
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[Instagram Fixer] Ошибка при обработке фото: {ex.Message}");
			return (mediaInput, null);
		}
	}

	private static void AttachNaturalPhoneExif(Image image)
	{
		var exif = new ExifProfile();

		// Стабильная актуальная модель (чтобы фото из одной карусели выглядели снятыми на один телефон)
		const string make = "Apple";
		const string model = "iPhone 15 Pro";
		const string software = "18.3.1";
		const string lensModel = "iPhone 15 Pro back triple camera 6.765mm f/1.78";

		// Реалистичное время съёмки: от 2 до 36 часов назад
		DateTime shotAt = DateTime.UtcNow.AddMinutes(-Random.Shared.Next(120, 36 * 60));
		string shotAtStr = shotAt.ToString("yyyy:MM:dd HH:mm:ss");

		// Реалистичные параметры экспозиции для дневного/комнатного кадра
		ushort[] isoOptions = { 50, 64, 80, 100, 125, 160, 200, 250, 320 };
		uint[] shutterDenoms = { 60, 100, 120, 160, 250, 320, 500, 800, 1000 };

		ushort iso = isoOptions[Random.Shared.Next(isoOptions.Length)];
		uint shutterDenom = shutterDenoms[Random.Shared.Next(shutterDenoms.Length)];

		exif.SetValue(ExifTag.Make, make);
		exif.SetValue(ExifTag.Model, model);
		exif.SetValue(ExifTag.Software, software);
		exif.SetValue(ExifTag.Orientation, (ushort)1);
		exif.SetValue(ExifTag.XResolution, new Rational(72, 1));
		exif.SetValue(ExifTag.YResolution, new Rational(72, 1));
		exif.SetValue(ExifTag.ResolutionUnit, (ushort)2); // дюймы

		exif.SetValue(ExifTag.DateTime, shotAtStr);
		exif.SetValue(ExifTag.DateTimeOriginal, shotAtStr);
		exif.SetValue(ExifTag.DateTimeDigitized, shotAtStr);

		exif.SetValue(ExifTag.ColorSpace, (ushort)1); // sRGB
		exif.SetValue(ExifTag.PixelXDimension, image.Width);
		exif.SetValue(ExifTag.PixelYDimension, image.Height);

		exif.SetValue(ExifTag.LensMake, make);
		exif.SetValue(ExifTag.LensModel, lensModel);
		exif.SetValue(ExifTag.FNumber, new Rational(178, 100));       // f/1.78
		exif.SetValue(ExifTag.FocalLength, new Rational(6765, 1000)); // 6.765 mm
		exif.SetValue(ExifTag.FocalLengthIn35mmFilm, (ushort)24);
		exif.SetValue(ExifTag.ExposureTime, new Rational(1, shutterDenom));
		exif.SetValue(ExifTag.ISOSpeedRatings, new ushort[] { iso });
		exif.SetValue(ExifTag.WhiteBalance, (ushort)0); // Auto
		exif.SetValue(ExifTag.Flash, (ushort)16);       // Вспышка не срабатывала

		image.Metadata.ExifProfile = exif;
	}

	public static bool IsVideoInput(string input)
	{
		if (string.IsNullOrWhiteSpace(input)) return false;

		if (File.Exists(input))
		{
			var ext = Path.GetExtension(input).ToLowerInvariant();
			return ext is ".mp4" or ".mov" or ".m4v" or ".avi" or ".webm";
		}

		if (input.Contains("video/mp4", StringComparison.OrdinalIgnoreCase) ||
			input.Contains("video/", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		var urlExt = Path.GetExtension(input.Split('?')[0]).ToLowerInvariant();
		return urlExt is ".mp4" or ".mov" or ".m4v" or ".avi" or ".webm";
	}

	public static string FixAspectRatioIfNeeded(string base64Image, bool stripMetadata = true)
	{
		if (base64Image.Contains("video/mp4") || base64Image.Contains("video/"))
		{
			return base64Image;
		}

		try
		{
			string prefix = "";
			string cleanBase64 = base64Image;

			if (base64Image.Contains(","))
			{
				var parts = base64Image.Split(',');
				prefix = parts[0] + ",";
				cleanBase64 = parts[1];
			}

			byte[] imageBytes = Convert.FromBase64String(cleanBase64);
			using var image = Image.Load(imageBytes);

			double currentRatio = (double)image.Width / image.Height;
			bool needsCrop = currentRatio < MIN_ASPECT_RATIO || currentRatio > MAX_ASPECT_RATIO;
			bool needsResize = image.Width > MAX_INSTAGRAM_WIDTH;

			// Если метка ИИ включена (чистить метаданные не нужно) и размеры уже валидные — не тратим CPU на пересборку
			if (!stripMetadata && !needsCrop && !needsResize)
			{
				return base64Image;
			}

			if (stripMetadata)
			{
				image.Metadata.ExifProfile = null;
				image.Metadata.IptcProfile = null;
				image.Metadata.XmpProfile = null;
			}

			if (currentRatio < MIN_ASPECT_RATIO)
			{
				int targetHeight = (int)Math.Floor(image.Width / MIN_ASPECT_RATIO);
				int excessHeight = image.Height - targetHeight;
				int cropTop = Math.Clamp((int)Math.Round(excessHeight * TOP_CROP_RATIO), 0, excessHeight);
				image.Mutate(ctx => ctx.Crop(new Rectangle(0, cropTop, image.Width, targetHeight)));
			}
			else if (currentRatio > MAX_ASPECT_RATIO)
			{
				int targetWidth = (int)Math.Floor(image.Height * MAX_ASPECT_RATIO);
				int cropLeft = (image.Width - targetWidth) / 2;
				image.Mutate(ctx => ctx.Crop(new Rectangle(cropLeft, 0, targetWidth, image.Height)));
			}

			if (image.Width > MAX_INSTAGRAM_WIDTH)
			{
				int newWidth = MAX_INSTAGRAM_WIDTH;
				int newHeight = (int)Math.Round((double)image.Height * MAX_INSTAGRAM_WIDTH / image.Width);
				image.Mutate(ctx => ctx.Resize(newWidth, newHeight));
			}

			using var ms = new MemoryStream();
			image.SaveAsJpeg(ms, new JpegEncoder { Quality = 100 });

			return prefix + Convert.ToBase64String(ms.ToArray());
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[Instagram Fixer] Ошибка при обработке фото: {ex.Message}");
			return base64Image;
		}
	}

	/// <summary>
	/// Универсальная очистка фото от меток ИИ (C2PA, EXIF, IPTC, XMP) 
	/// с пересборкой в чистый JPEG. Поддерживает и путь к файлу на диске, и Base64!
	/// </summary>
	public static byte[] CleanAndPrepareImageBytes(string imageInput)
	{
		byte[] imageBytes;

		// 1. Читаем байты (с диска или из Base64)
		if (File.Exists(imageInput))
		{
			imageBytes = File.ReadAllBytes(imageInput);
		}
		else
		{
			string cleanBase64 = imageInput.Contains(",") ? imageInput.Split(',')[1] : imageInput;
			imageBytes = Convert.FromBase64String(cleanBase64);
		}

		try
		{
			using var image = Image.Load(imageBytes);

			// Применяем поворот камеры ДО удаления EXIF, иначе вертикальные фото с телефона лягут набок!
			image.Mutate(ctx => ctx.AutoOrient());

			// 2. ГАРАНТИРОВАННОЕ УДАЛЕНИЕ МЕТОК ИИ
			image.Metadata.ExifProfile = null;
			image.Metadata.IptcProfile = null;
			image.Metadata.XmpProfile = null;

			// 3. Минимальный микро-кроп (1 пиксель), чтобы сбить нейросетевые хеши водяных знаков (SynthID)
			if (image.Width > 10 && image.Height > 10)
			{
				// Легкий кроп по 1px с краев (глазом незаметно, но хеш картинки полностью меняется)
				image.Mutate(ctx => ctx.Crop(new Rectangle(1, 1, image.Width - 2, image.Height - 2)));
			}

			// 4. Пересборка в чистый JPEG высокого качества (98%)
			using var ms = new MemoryStream();
			var encoder = new JpegEncoder { Quality = 98 };
			image.SaveAsJpeg(ms, encoder);

			return ms.ToArray();
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[Image Cleaner] Ошибка очистки метаданных: {ex.Message}. Отправляем оригинал.");
			return imageBytes;
		}
	}
}