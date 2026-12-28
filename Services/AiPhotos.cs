using System.Collections.Concurrent;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace Valuation.Api.Services
{
    /// <summary>
    /// Case photos in the form the AI models are sent them: the picture itself, as a data URL,
    /// not a link to it. A photo's link has the vehicle number and the applicant's phone number
    /// in it, which no AI company needs to be told, and a host that cannot open one link
    /// refuses the whole request.
    /// </summary>
    public static class AiPhotos
    {
        // Nearly every photo is 200 to 400 KB and goes as it is. The few phone originals are
        // made smaller, so that a whole case stays well under the hosts' request limits. 2048
        // pixels is still more than the usual case photo has (1600 or 1280).
        private const int LargestAsIs = 2_000_000;
        private const int LongestSide = 2048;

        // The formats phones and the portal send. The library knows more, going by a file's
        // content, and its TIFF reader has known holes (GHSA-v76p-62qx-wwq2).
        private static readonly DecoderOptions PhotoFormats = new()
        {
            Configuration = new Configuration(new JpegConfigurationModule(), new PngConfigurationModule(), new WebpConfigurationModule())
        };

        /// <summary>Slot key to data URL. A photo that cannot be fetched or opened is left out.</summary>
        public static async Task<Dictionary<string, string>> LoadAsync(
            HttpClient http, IReadOnlyDictionary<string, string> links, CancellationToken ct)
        {
            var loaded = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

            // Four at a time: a phone original takes about 50 MB while it is made smaller.
            await Parallel.ForEachAsync(links, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (photo, stop) =>
                {
                    if (await FetchAsync(http, photo.Value, stop) is { } bytes && ToDataUrl(bytes) is { } data)
                        loaded[photo.Key] = data;
                });

            // In the case's own order, which is the order the models see them in.
            return links.Keys.Where(loaded.ContainsKey).ToDictionary(k => k, k => loaded[k], StringComparer.Ordinal);
        }

        private static async Task<byte[]?> FetchAsync(HttpClient http, string link, CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await http.GetByteArrayAsync(link, ct);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    if (attempt == 3) return null;
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                }
            }
        }

        /// <summary>The photo as a data URL, or null when it is not a JPEG, PNG or WebP picture.</summary>
        public static string? ToDataUrl(byte[] bytes)
        {
            var type = bytes switch
            {
                [0xFF, 0xD8, ..] => "image/jpeg",
                [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
                [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => "image/webp",
                _ => null
            };
            if (type is null) return null;

            if (bytes.Length > LargestAsIs)
            {
                try
                {
                    using var image = Image.Load(PhotoFormats, bytes);
                    image.Mutate(x => x.AutoOrient());
                    if (Math.Max(image.Width, image.Height) > LongestSide)
                        image.Mutate(x => x.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(LongestSide, LongestSide) }));
                    using var smaller = new MemoryStream();
                    image.SaveAsJpeg(smaller, new JpegEncoder { Quality = 85 });
                    (bytes, type) = (smaller.ToArray(), "image/jpeg");
                }
                catch (ImageFormatException)
                {
                    return null;
                }
            }

            return $"data:{type};base64,{Convert.ToBase64String(bytes)}";
        }
    }
}
