using AnikiChatBot.Modules;
using AnikiChatBot.Modules.Media;

namespace AnikiChatBot.Tests
{
    public class MediaLinkTests
    {
        private readonly MediaModule _module = new MediaModule("yt-dlp.exe", "ffmpeg.exe", null);

        [Fact]
        public void Retries_only_transient_yt_dlp_errors()
        {
            Assert.True(YtDlp.IsTransientError("ERROR: [TikTok] 1: Unable to extract universal data for rehydration; please report"));
            Assert.False(YtDlp.IsTransientError("ERROR: [TikTok] 1: Video not available"));
        }

        [Fact]
        public void Passes_deno_to_yt_dlp_when_present()
        {
            Assert.Equal(["--js-runtimes", "deno:C:/DENO/deno.exe"], YtDlp.JsRuntimeArgs("C:/DENO/deno.exe"));
            Assert.Empty(YtDlp.JsRuntimeArgs(null));
        }

        [Theory]
        [InlineData("https://www.youtube.com/shorts/Mr8EzFVaWA4", typeof(YouTubeSource))]
        [InlineData("https://youtube.com/shorts/Mr8EzFVaWA4?si=abc", typeof(YouTubeSource))]
        [InlineData("https://m.youtube.com/shorts/Mr8EzFVaWA4", typeof(YouTubeSource))]
        [InlineData("https://www.youtube.com/post/Ugkx5zjY-EF1Nnx3mEo2eYqtI74IFq7JBHzA", typeof(YouTubeSource))]
        [InlineData("https://www.youtube.com/channel/UCBR8-60-B28hp2BmDPdntcQ/community?lb=Ugkx5zjY", typeof(YouTubeSource))]
        [InlineData("https://www.instagram.com/reel/Chunk8-jurw/", typeof(InstagramSource))]
        [InlineData("https://www.instagram.com/reels/Chunk8-jurw/", typeof(InstagramSource))]
        [InlineData("https://www.instagram.com/p/BQ0eAlwhDrw/?img_index=1", typeof(InstagramSource))]
        [InlineData("https://www.instagram.com/someuser/p/BQ0eAlwhDrw/", typeof(InstagramSource))]
        [InlineData("https://www.instagram.com/share/abc123", typeof(InstagramSource))]
        [InlineData("https://www.tiktok.com/@user/video/6984138651336838402", typeof(TikTokSource))]
        [InlineData("https://www.tiktok.com/@user/photo/7240568259186019630", typeof(TikTokSource))]
        [InlineData("https://vm.tiktok.com/ZMabcdef/", typeof(TikTokSource))]
        [InlineData("https://x.com/user/status/1790637656616943991", typeof(XSource))]
        [InlineData("https://twitter.com/user/status/1790637656616943991?s=20", typeof(XSource))]
        [InlineData("https://mobile.twitter.com/user/status/1790637656616943991", typeof(XSource))]
        [InlineData("https://fxtwitter.com/user/status/1790637656616943991", typeof(XSource))]
        [InlineData("https://www.reddit.com/r/videos/comments/1abcde/some_title/", typeof(YtDlpSource))]
        [InlineData("https://www.reddit.com/r/videos/s/AbCdEf123", typeof(YtDlpSource))]
        [InlineData("https://v.redd.it/abc123xyz", typeof(YtDlpSource))]
        [InlineData("https://vk.com/video-12345_67890", typeof(YtDlpSource))]
        [InlineData("https://vk.com/clip-12345_67890", typeof(YtDlpSource))]
        [InlineData("https://vkvideo.ru/video-12345_67890", typeof(YtDlpSource))]
        [InlineData("https://vk.com/feed?z=video-12345_67890", typeof(YtDlpSource))]
        [InlineData("https://clips.twitch.tv/FunnyClipSlug-abc", typeof(YtDlpSource))]
        [InlineData("https://www.twitch.tv/streamer/clip/FunnyClipSlug-abc", typeof(YtDlpSource))]
        [InlineData("https://www.pinterest.com/pin/123456789/", typeof(YtDlpSource))]
        [InlineData("https://ru.pinterest.com/pin/123456789/", typeof(YtDlpSource))]
        [InlineData("https://pin.it/abc123", typeof(YtDlpSource))]
        public void Routes_link_to_source(string url, Type expected)
        {
            var source = _module.FindSource(new Uri(url));
            Assert.NotNull(source);
            Assert.IsType(expected, source);
        }

        [Theory]
        [InlineData("https://box.com/status/123")]
        [InlineData("https://notx.com/user/status/123")]
        [InlineData("https://www.youtube.com/watch?v=Mr8EzFVaWA4")]
        [InlineData("https://www.youtube.com/@YouTube")]
        [InlineData("https://www.instagram.com/someuser/")]
        [InlineData("https://x.com/user")]
        [InlineData("https://example.com/p/abc")]
        [InlineData("https://www.reddit.com/r/videos/")]
        [InlineData("https://www.twitch.tv/streamer")]
        [InlineData("https://vk.com/id12345")]
        [InlineData("https://www.pinterest.com/someuser/")]
        public void Ignores_unsupported_links(string url)
        {
            Assert.Null(_module.FindSource(new Uri(url)));
        }

        [Fact]
        public void Extracts_links_and_trims_punctuation()
        {
            var links = MediaModule.ExtractLinks("глянь (https://x.com/a/status/1). И ещё https://www.tiktok.com/@a/video/2, круто!")
                .Select(u => u.ToString())
                .ToList();

            Assert.Equal(["https://x.com/a/status/1", "https://www.tiktok.com/@a/video/2"], links);
        }


        [Fact]
        public void Extracts_links_without_scheme_only_with_path()
        {
            var links = MediaModule.ExtractLinks("глянь instagram.com/reel/abc и www.tiktok.com/@a/video/2, а ещё зайди на x.com или пиши a@x.com/b")
                .Select(u => u.ToString())
                .ToList();

            Assert.Equal(["https://instagram.com/reel/abc", "https://www.tiktok.com/@a/video/2"], links);
        }
        [Fact]
        public void Caption_has_author_link_and_escapes_html()
        {
            Assert.Equal(
                "<b><a href=\"tg://user?id=42\">Вася</a></b>: <a href=\"https://x.com/a/status/1\">ссылка</a>",
                MediaModule.BuildCaption("Вася", 42, "https://x.com/a/status/1", null));

            Assert.Equal(
                "<b><a href=\"tg://user?id=42\">Вася &lt;3</a></b>: <a href=\"https://x.com/a?b=1&amp;c=2\">ссылка</a>\nсмотри &amp; угорай",
                MediaModule.BuildCaption("Вася <3", 42, "https://x.com/a?b=1&c=2", "смотри & угорай"));
        }

        [Fact]
        public void Caption_without_author_id_has_plain_name()
        {
            Assert.Equal(
                "<b>Мой канал</b>: <a href=\"https://x.com/a\">ссылка</a>",
                MediaModule.BuildCaption("Мой канал", null, "https://x.com/a", null));
        }

        [Fact]
        public void Caption_trims_long_text()
        {
            string caption = MediaModule.BuildCaption("Вася", 42, "https://x.com/a", new string('а', 2000));
            Assert.True(caption.Length < 1024);
            Assert.EndsWith("…", caption);
        }

        [Theory]
        [InlineData("https://x.com/a/status/1", "")]
        [InlineData("смотри https://x.com/a/status/1 жесть", "смотри жесть")]
        [InlineData("https://x.com/a/status/1\nвторая строка", "вторая строка")]
        [InlineData("тут https://x.com/a/status/1 и тут https://example.com", "тут и тут https://example.com")]
        public void Removes_only_downloaded_links_from_text(string text, string expected)
        {
            Assert.Equal(expected, MediaModule.RemoveLinks(text, ["https://x.com/a/status/1"]));
        }

        [Theory]
        [InlineData("soy", true)]
        [InlineData("SOY", true)]
        [InlineData("смотри soy", true)]
        [InlineData("soy!", true)]
        [InlineData("soybean", false)]
        [InlineData("смотри какая жесть", false)]
        [InlineData("", false)]
        public void Detects_quiet_mode(string textWithoutLinks, bool expected)
        {
            Assert.Equal(expected, MediaModule.IsQuiet(textWithoutLinks));
        }

        [Fact]
        public void Soy_inside_link_does_not_trigger_quiet_mode()
        {
            string text = "https://www.youtube.com/shorts/soy12345678";
            string withoutLinks = MediaModule.RemoveLinks(text, ["https://www.youtube.com/shorts/soy12345678"]);

            Assert.False(MediaModule.IsQuiet(withoutLinks));
        }

        [Fact]
        public void Takes_at_most_three_distinct_links()
        {
            string text = "https://a.com/1 https://a.com/1 https://a.com/2 https://a.com/3 https://a.com/4";
            Assert.Equal(3, MediaModule.ExtractLinks(text).Count());
        }

        [Theory]
        [InlineData(
            "https://yt3.ggpht.com/ADvaP1irX6wM8AY3=s288-c-fcrop64=1,00000000ffffffff-rw-nd-v1",
            "https://yt3.ggpht.com/ADvaP1irX6wM8AY3=s2048-rj")]
        [InlineData(
            "//yt3.ggpht.com/svVdB6UKoHiZ=s288-nd-v1-rwa",
            "https://yt3.ggpht.com/svVdB6UKoHiZ=s2048-rj")]
        public void YouTube_post_image_is_requested_in_full_size_jpeg(string thumbnail, string expected)
        {
            Assert.Equal(expected, YouTubeSource.ToFullSize(thumbnail));
        }

        [Fact]
        public void Compression_bitrate_fits_target_size()
        {
            long target = 48L * 1024 * 1024;

            int kbps = FFmpeg.CalculateVideoKbps(target, 600);
            Assert.InRange(kbps, 450, 550);

            double bytes = (kbps + 96) * 1000 / 8.0 * 600;
            Assert.True(bytes < target);
        }

        [Fact]
        public void Retries_send_only_after_connection_failure()
        {
            Assert.True(MediaModule.IsConnectionFailure(
                new Telegram.Bot.Exceptions.RequestException("Bot API Service Failure", new HttpRequestException("connection failed"))));
            Assert.False(MediaModule.IsConnectionFailure(
                new Telegram.Bot.Exceptions.RequestException("Bot API Request timed out", new TaskCanceledException())));
            Assert.False(MediaModule.IsConnectionFailure(
                new Telegram.Bot.Exceptions.ApiRequestException("Bad Request: file is too big", 400)));
            Assert.False(MediaModule.IsConnectionFailure(new InvalidOperationException("yt-dlp: error")));
        }
    }
}
