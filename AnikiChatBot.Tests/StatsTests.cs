namespace AnikiChatBot.Tests
{
    public class StatsTests : IDisposable
    {
        private readonly string _file = $"stats_test_{Guid.NewGuid():N}.json";

        public void Dispose()
        {
            File.Delete(_file);
            File.Delete(Path.ChangeExtension(_file, ".month.json"));
        }

        [Theory]
        [InlineData("2026-12-01 13:00", "2026-12-31 20:00")]
        [InlineData("2026-12-31 20:00", "2027-01-31 20:00")]
        [InlineData("2027-01-31 21:00", "2027-02-28 20:00")]
        public void Next_month_report_is_last_day_evening(string from, string expected)
        {
            Assert.Equal(DateTime.Parse(expected), StatsService.NextMonthReportTime(DateTime.Parse(from)));
        }

        [Fact]
        public void Month_stats_survive_weekly_reset()
        {
            var stats = new StatsService(_file);
            stats.RecordMedia(-1);
            stats.StartNewPeriod(DateTime.Now);
            stats.RecordMedia(-1);
            stats.Flush();

            var restarted = new StatsService(_file);
            Assert.Equal(1, restarted.GetChat(-1).MediaSent);
            Assert.Equal(2, restarted.GetMonthChat(-1).MediaSent);
        }

        [Fact]
        public void Report_fits_into_one_message_after_raid()
        {
            var stats = new StatsService.ChatStats
            {
                JoinedMembers = Enumerable.Range(1, 500).Select(i => new string('x', 100) + i).ToList()
            };

            string report = StatsService.BuildReport(stats, DateTime.Now, DateTime.Now, "owner", "месяца");
            Assert.True(report.Length < 4096);
            Assert.Contains($"и ещё {500 - StatsService.MaxNamesInReport}", report);
        }

        [Theory]
        [InlineData("2026-09-23 12:00", "2026-09-27 20:00")]
        [InlineData("2026-09-27 19:59", "2026-09-27 20:00")]
        [InlineData("2026-09-27 20:00", "2026-10-04 20:00")]
        [InlineData("2026-09-27 21:00", "2026-10-04 20:00")]
        public void Next_report_is_sunday_evening(string from, string expected)
        {
            Assert.Equal(DateTime.Parse(expected), StatsService.NextReportTime(DateTime.Parse(from)));
        }

        [Fact]
        public void Report_is_due_after_sunday_evening_even_if_bot_was_off()
        {
            var stats = new StatsService(_file);
            stats.StartNewPeriod(DateTime.Parse("2026-09-20 20:00"));

            Assert.False(stats.IsReportDue(DateTime.Parse("2026-09-27 19:00")));
            Assert.True(stats.IsReportDue(DateTime.Parse("2026-09-27 20:05")));
            Assert.True(stats.IsReportDue(DateTime.Parse("2026-09-29 09:00")));
        }

        [Fact]
        public void Counts_per_chat_and_survives_restart()
        {
            var stats = new StatsService(_file);
            stats.RecordMedia(-1);
            stats.RecordMedia(-1);
            stats.RecordConversion(-1);
            stats.RecordReply(-2);
            stats.RecordLeft(-1, "Вася");

            stats.Flush();
            var restarted = new StatsService(_file);
            var chat1 = restarted.GetChat(-1);

            Assert.Equal(2, chat1.MediaSent);
            Assert.Equal(1, chat1.Conversions);
            Assert.Equal(0, chat1.RepliesSent);
            Assert.Equal(["Вася"], chat1.LeftMembers);
            Assert.Equal(1, restarted.GetChat(-2).RepliesSent);
            Assert.Equal(0, restarted.GetChat(-3).MediaSent);
        }

        [Fact]
        public void New_period_resets_counters()
        {
            var stats = new StatsService(_file);
            stats.RecordMedia(-1);
            stats.StartNewPeriod(DateTime.Now);

            Assert.Equal(0, stats.GetChat(-1).MediaSent);
        }

        [Fact]
        public void Builds_report_with_owner_tag()
        {
            var chat = new StatsService.ChatStats
            {
                MediaSent = 12, Conversions = 30, RepliesSent = 5,
                JoinedMembers = ["Коля (@kolya)"], LeftMembers = ["Вася (@vasya)", "Петя"]
            };

            string report = StatsService.BuildReport(chat, DateTime.Parse("2026-09-20"), DateTime.Parse("2026-09-27"), "@owner");

            Assert.Equal(
                "📊 Итоги недели (20.09 – 27.09)\n\n" +
                "Скачано медиа: 12\n" +
                "Конвертаций валют: 30\n" +
                "Автоответов: 5\n" +
                "Зашли в чат (1): Коля (@kolya)\n" +
                "Покинули чат (2): Вася (@vasya), Петя\n\n" +
                "@owner",
                report.Replace("\r\n", "\n"));
        }

        [Fact]
        public void Joined_members_are_counted_once_and_reset_weekly()
        {
            var stats = new StatsService(_file);
            stats.RecordJoined(-1, "Коля");
            stats.RecordJoined(-1, "Коля");
            stats.RecordJoined(-1, "Маша");

            Assert.Equal(["Коля", "Маша"], stats.GetChat(-1).JoinedMembers);

            stats.StartNewPeriod(DateTime.Now);
            Assert.Empty(stats.GetChat(-1).JoinedMembers);
        }

        [Fact]
        public void Report_without_leavers_says_so()
        {
            string report = StatsService.BuildReport(new StatsService.ChatStats(), DateTime.Now, DateTime.Now, null);

            Assert.Contains("Никто не покинул чат", report);
            Assert.Contains("Никто не зашёл в чат", report);
            Assert.DoesNotContain("@", report);
            Assert.DoesNotContain("Игра", report);
        }

        [Fact]
        public void Report_shows_top_3_active()
        {
            var stats = new StatsService(_file);
            for (int i = 0; i < 5; i++) stats.RecordMessage(-1, 1, "Вася");
            for (int i = 0; i < 9; i++) stats.RecordMessage(-1, 2, "Петя");
            for (int i = 0; i < 2; i++) stats.RecordMessage(-1, 3, "Коля");
            stats.RecordMessage(-1, 4, "Маша");

            string report = StatsService.BuildReport(stats.GetChat(-1), DateTime.Now, DateTime.Now, null).Replace("\r\n", "\n");

            Assert.Contains(
                "💬 Самые активные\n" +
                "🥇 Петя — 9 сообщ.\n" +
                "🥈 Вася — 5 сообщ.\n" +
                "🥉 Коля — 2 сообщ.",
                report);
            Assert.DoesNotContain("Маша", report);
        }
    }
}
