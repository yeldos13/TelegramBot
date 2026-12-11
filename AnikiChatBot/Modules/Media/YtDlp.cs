using System.Text;
using System.Text.Json;

namespace AnikiChatBot.Modules.Media
{
    public class YtDlp
    {
        private const string VideoFormat = "bv*+ba[format_note*=original]/bv*+ba/b";

        private const string VideoSort = "lang,vcodec:h264,res:720,acodec:aac,size:48M";

        public const int MaxItems = 30;

        private readonly string _exePath;
        private readonly string _ffmpegPath;
        private readonly string? _cookiesFile;
        private readonly string? _jsRuntimePath;

        public YtDlp(string exePath, string ffmpegPath, string? cookiesFile, string? jsRuntimePath = null)
        {
            _exePath = exePath;
            _ffmpegPath = ffmpegPath;
            _cookiesFile = cookiesFile;
            _jsRuntimePath = !string.IsNullOrEmpty(jsRuntimePath) && File.Exists(jsRuntimePath) ? jsRuntimePath : null;
            if (!string.IsNullOrEmpty(jsRuntimePath) && _jsRuntimePath == null)
                Console.Error.WriteLine($"[yt-dlp] Не найден JS-движок {jsRuntimePath}, YouTube может отдавать не все форматы");
        }

        private static readonly TimeSpan TransientRetryDelay = TimeSpan.FromSeconds(15);

        public static bool IsTransientError(string stderr) =>
            stderr.Contains("Unable to extract universal data for rehydration", StringComparison.OrdinalIgnoreCase);

        public static IEnumerable<string> JsRuntimeArgs(string? path) =>
            path == null ? [] : ["--js-runtimes", "deno:" + path];

        public async Task<List<MediaItem>> ExtractAsync(string url, string workDir, CancellationToken ct, bool singleVideo = false)
        {
            bool useCookies = false;
            string[] infoArgs = singleVideo
                ? ["-J", "--ignore-no-formats-error", "--playlist-items", "1", url]
                : ["-J", "--ignore-no-formats-error", url];
            var info = await RunAsync(infoArgs, ct, useCookies: false);

            if (Failed(info) && IsTransientError(info.StdErr))
            {
                Console.WriteLine($"[yt-dlp] {url}: сайт не отдал страницу ({LastLine(info.StdErr)}), повторю через {TransientRetryDelay.TotalSeconds:0} с");
                await Task.Delay(TransientRetryDelay, ct);
                info = await RunAsync(infoArgs, ct, useCookies: false);
            }

            if (Failed(info) && HasCookies)
            {
                Console.WriteLine($"[yt-dlp] {url}: без аккаунта не вышло ({LastLine(info.StdErr)}), пробую с cookies");
                var withCookies = await RunAsync(infoArgs, ct, useCookies: true);
                if (!Failed(withCookies))
                {
                    info = withCookies;
                    useCookies = true;
                }
            }

            if (Failed(info))
                throw new InvalidOperationException($"yt-dlp: {LastLine(info.StdErr)}");

            string infoPath = Path.Combine(workDir, "info.json");
            await File.WriteAllTextAsync(infoPath, info.StdOut, ct);

            using var doc = JsonDocument.Parse(info.StdOut);
            var root = doc.RootElement;

            if (singleVideo && root.TryGetProperty("entries", out _))
            {
                Console.WriteLine($"[yt-dlp] {url}: это не одно видео, а подборка или профиль — пропускаю");
                return [];
            }

            var entries = root.TryGetProperty("entries", out var entriesProp) && entriesProp.ValueKind == JsonValueKind.Array
                ? entriesProp.EnumerateArray().ToList()
                : [root];

            var items = new List<MediaItem>();
            for (int i = 0; i < entries.Count && i < MaxItems; i++)
            {
                var entry = entries[i];
                if (HasVideo(entry))
                {
                    items.Add(new MediaItem
                    {
                        Kind = MediaKind.Video,
                        Index = i + 1,
                        Width = entry.GetInt("width"),
                        Height = entry.GetInt("height"),
                        Duration = entry.GetInt("duration")
                    });
                }
                else if (GetBestThumbnail(entry) is { } imageUrl)
                {
                    items.Add(new MediaItem { Kind = MediaKind.Photo, Index = i + 1, Url = imageUrl });
                }
            }

            if (items.Any(x => x.Kind == MediaKind.Video))
            {
                var download = await RunAsync(
                [
                    "--load-info-json", infoPath,
                    "-f", VideoFormat,
                    "-S", VideoSort,
                    "--merge-output-format", "mp4",
                    "--max-filesize", "500M",
                    "--ignore-errors",
                    "--ignore-no-formats-error",
                    "-o", Path.Combine(workDir, "%(playlist_index|1)s.%(ext)s")
                ], ct, useCookies);

                foreach (var item in items.Where(x => x.Kind == MediaKind.Video))
                {
                    item.FilePath = Directory.GetFiles(workDir, $"{item.Index}.*")
                        .FirstOrDefault(f => f.EndsWith(".mp4") || f.EndsWith(".webm") || f.EndsWith(".mkv") || f.EndsWith(".mov"));
                }

                if (items.Any(x => x.Kind == MediaKind.Video && x.FilePath == null))
                    Console.Error.WriteLine($"[yt-dlp] {url}: не все видео скачались. {LastLine(download.StdErr)}");
            }

            return items.Where(x => x.Kind == MediaKind.Photo || x.FilePath != null).ToList();
        }

        public async Task<string> DumpPageAsync(string url, CancellationToken ct)
        {
            var result = await RunAsync(["--dump-pages", "--simulate", "--ignore-no-formats-error", "--no-playlist", url], ct);

            var pages = new StringBuilder();
            foreach (string line in result.StdOut.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('['))
                    continue;

                try
                {
                    pages.AppendLine(Encoding.UTF8.GetString(Convert.FromBase64String(trimmed)));
                }
                catch (FormatException)
                {
                }
            }

            return pages.ToString();
        }

        public enum CookieStatus { NotConfigured, Valid, Invalid, Unknown }

        private const string CookieCheckUrl = "https://www.instagram.com/p/BQ0eAlwhDrw/";

        public async Task<CookieStatus> CheckInstagramCookiesAsync(CancellationToken ct)
        {
            if (!HasCookies)
                return CookieStatus.NotConfigured;

            string[] args = ["--ignore-no-formats-error", "--simulate", "--print", "id", CookieCheckUrl];

            var withCookies = await RunAsync(args, ct, useCookies: true);
            bool invalidWarning = withCookies.StdErr.Contains("no longer valid", StringComparison.OrdinalIgnoreCase);

            if (!Failed(withCookies) && !invalidWarning)
                return CookieStatus.Valid;

            var anonymous = await RunAsync(args, ct, useCookies: false);
            return Failed(anonymous) ? CookieStatus.Unknown : CookieStatus.Invalid;
        }

        public async Task<string> GetVersionAsync(CancellationToken ct)
        {
            try
            {
                var result = await RunAsync(["--version"], ct, addCommonArgs: false);
                return result.ExitCode == 0 ? result.StdOut.Trim() : "ошибка запуска";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"не запускается: {ex.Message}";
            }
        }

        public async Task<string?> UpdateAsync(CancellationToken ct)
        {
            try
            {
                var result = await RunAsync(["-U"], ct, addCommonArgs: false);
                if (result.ExitCode != 0)
                    return LastLine(result.StdErr + "\n" + result.StdOut);

                Console.WriteLine($"[yt-dlp] {LastLine(result.StdOut)}");
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ex.Message;
            }
        }

        private static bool HasVideo(JsonElement entry)
        {
            if (!entry.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array)
                return false;

            return formats.EnumerateArray().Any(f => f.GetStringOrNull("vcodec") != "none");
        }

        private static string? GetBestThumbnail(JsonElement entry)
        {
            if (!entry.TryGetProperty("thumbnails", out var thumbnails) || thumbnails.ValueKind != JsonValueKind.Array)
                return entry.GetStringOrNull("thumbnail");

            var list = thumbnails.EnumerateArray().Where(t => t.GetStringOrNull("url") != null).ToList();
            if (list.Count == 0)
                return null;

            var best = list.Any(t => t.GetInt("width") != null)
                ? list.MaxBy(t => (t.GetInt("width") ?? 0) * (t.GetInt("height") ?? 0))
                : list[^1];

            return best.GetStringOrNull("url");
        }

        private bool HasCookies => !string.IsNullOrEmpty(_cookiesFile) && File.Exists(_cookiesFile);

        private static bool Failed((int ExitCode, string StdOut, string StdErr) result) =>
            result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut);

        private Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
            IEnumerable<string> args, CancellationToken ct, bool useCookies = false, bool addCommonArgs = true)
        {
            var allArgs = new List<string>();

            if (addCommonArgs)
            {
                allArgs.AddRange(["--no-update", "--no-progress", "--ffmpeg-location", _ffmpegPath]);
                allArgs.AddRange(JsRuntimeArgs(_jsRuntimePath));
            }

            if (useCookies && HasCookies)
                allArgs.AddRange(["--cookies", _cookiesFile!]);

            allArgs.AddRange(args);
            return ProcessRunner.RunAsync(_exePath, allArgs, ct);
        }

        private static string LastLine(string text) => ProcessRunner.LastLine(text);
    }
}
