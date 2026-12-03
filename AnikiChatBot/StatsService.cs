using System.Text;
using System.Text.Json;

namespace AnikiChatBot
{
    public class StatsService
    {
        private const string FilePath = "stats.json";

        public const DayOfWeek ReportDay = DayOfWeek.Sunday;
        public static readonly TimeSpan ReportTime = TimeSpan.FromHours(20);

        public class ChatStats
        {
            public int MediaSent { get; set; }
            public int Conversions { get; set; }
            public int RepliesSent { get; set; }
            public List<string> JoinedMembers { get; set; } = new();
            public List<string> LeftMembers { get; set; } = new();

            public Dictionary<long, WeekPlayer> Players { get; set; } = new();
        }

        public class WeekPlayer
        {
            public string Name { get; set; } = "";
            public int Messages { get; set; }
        }


        public class State
        {
            public DateTime PeriodStart { get; set; }
            public Dictionary<long, ChatStats> Chats { get; set; } = new();
        }

        private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);

        private readonly object _lock = new object();
        private readonly string _filePath;
        private readonly string _monthPath;
        private readonly PeriodicSaver _saver;
        private State _state;
        private State _month;

        public StatsService(string filePath = FilePath)
        {
            _filePath = filePath;
            _monthPath = Path.ChangeExtension(filePath, ".month.json");
            _state = JsonFile.Load<State>(filePath, "Stats") ?? new State { PeriodStart = DateTime.Now };
            _month = JsonFile.Load<State>(_monthPath, "Stats") ?? new State { PeriodStart = DateTime.Now };
            _saver = new PeriodicSaver(() =>
            {
                JsonFile.Save(_filePath, _state, "Stats");
                JsonFile.Save(_monthPath, _month, "Stats");
            }, _lock, SaveInterval);
        }

        public void Flush() => _saver.Flush();

        public DateTime PeriodStart
        {
            get { lock (_lock) return _state.PeriodStart; }
        }

        public DateTime MonthStart
        {
            get { lock (_lock) return _month.PeriodStart; }
        }

        public static DateTime NextMonthReportTime(DateTime from)
        {
            var candidate = new DateTime(from.Year, from.Month, 1).AddMonths(1).AddDays(-1) + ReportTime;
            return candidate > from ? candidate : new DateTime(from.Year, from.Month, 1).AddMonths(2).AddDays(-1) + ReportTime;
        }

        public bool IsMonthReportDue(DateTime now) => now >= NextMonthReportTime(MonthStart);

        public ChatStats GetMonthChat(long chatId)
        {
            lock (_lock)
                return Copy(_month, chatId);
        }

        public void StartNewMonth(DateTime now)
        {
            lock (_lock)
            {
                _month = new State { PeriodStart = now };
                _saver.SaveNow();
            }
        }

        public void RecordMedia(long chatId) => Update(chatId, s => s.MediaSent++);
        public void RecordConversion(long chatId) => Update(chatId, s => s.Conversions++);
        public void RecordReply(long chatId) => Update(chatId, s => s.RepliesSent++);
        public void RecordJoined(long chatId, string name) => Update(chatId, s =>
        {
            if (!s.JoinedMembers.Contains(name))
                s.JoinedMembers.Add(name);
        });

        public void RecordLeft(long chatId, string name) => Update(chatId, s => s.LeftMembers.Add(name));

        public void RecordMessage(long chatId, long userId, string name) =>
            Update(chatId, s => GetPlayer(s, userId, name).Messages++);

        public void RemoveMessages(long chatId, long userId, int count) =>
            Update(chatId, s =>
            {
                if (s.Players.TryGetValue(userId, out var player))
                    player.Messages = Math.Max(0, player.Messages - count);
            });

        public List<(long UserId, string Name)> GetActivePlayers(long chatId)
        {
            lock (_lock)
                return _state.Chats.GetValueOrDefault(chatId)?.Players
                    .Where(p => p.Value.Messages > 0).Select(p => (p.Key, p.Value.Name)).ToList() ?? [];
        }

        private static WeekPlayer GetPlayer(ChatStats stats, long userId, string name)
        {
            if (!stats.Players.TryGetValue(userId, out var player))
                stats.Players[userId] = player = new WeekPlayer();
            player.Name = name;
            return player;
        }

        public ChatStats GetChat(long chatId)
        {
            lock (_lock)
                return Copy(_state, chatId);
        }

        private static ChatStats Copy(State state, long chatId)
        {
            var s = state.Chats.GetValueOrDefault(chatId) ?? new ChatStats();
            return new ChatStats
            {
                MediaSent = s.MediaSent,
                Conversions = s.Conversions,
                RepliesSent = s.RepliesSent,
                JoinedMembers = s.JoinedMembers.ToList(),
                LeftMembers = s.LeftMembers.ToList(),
                Players = s.Players.ToDictionary(p => p.Key,
                    p => new WeekPlayer { Name = p.Value.Name, Messages = p.Value.Messages })
            };
        }

        public static DateTime NextReportTime(DateTime from)
        {
            var candidate = from.Date + ReportTime;
            while (candidate.DayOfWeek != ReportDay || candidate <= from)
                candidate = candidate.AddDays(1).Date + ReportTime;
            return candidate;
        }

        public bool IsReportDue(DateTime now) => now >= NextReportTime(PeriodStart);

        public void StartNewPeriod(DateTime now)
        {
            lock (_lock)
            {
                _state = new State { PeriodStart = now };
                _saver.SaveNow();
            }
        }

        public const int MaxNamesInReport = 30;

        private static string JoinNames(List<string> names)
        {
            string text = string.Join(", ", names.Take(MaxNamesInReport).Select(n => n.Length > 60 ? n[..60] + "…" : n));
            return names.Count > MaxNamesInReport ? $"{text} и ещё {names.Count - MaxNamesInReport}" : text;
        }

        public static string BuildReport(ChatStats stats, DateTime from, DateTime to, string? ownerUsername, string period = "недели")
        {
            var sb = new StringBuilder();
            sb.AppendLine($"📊 Итоги {period} ({from:dd.MM} – {to:dd.MM})");
            sb.AppendLine();
            sb.AppendLine($"Скачано медиа: {stats.MediaSent}");
            sb.AppendLine($"Конвертаций валют: {stats.Conversions}");
            sb.AppendLine($"Автоответов: {stats.RepliesSent}");

            sb.AppendLine(stats.JoinedMembers.Count == 0
                ? "Никто не зашёл в чат"
                : $"Зашли в чат ({stats.JoinedMembers.Count}): {JoinNames(stats.JoinedMembers)}");

            sb.AppendLine(stats.LeftMembers.Count == 0
                ? "Никто не покинул чат"
                : $"Покинули чат ({stats.LeftMembers.Count}): {JoinNames(stats.LeftMembers)}");

            var active = stats.Players.Values.Where(p => p.Messages > 0).OrderByDescending(p => p.Messages).Take(3).ToList();
            if (active.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("💬 Самые активные");
                string[] medals = ["🥇", "🥈", "🥉"];
                for (int i = 0; i < active.Count; i++)
                    sb.AppendLine($"{medals[i]} {active[i].Name} — {active[i].Messages} сообщ.");
            }

            string? tag = ownerUsername?.TrimStart('@');
            if (!string.IsNullOrEmpty(tag))
            {
                sb.AppendLine();
                sb.Append($"@{tag}");
            }

            return sb.ToString().TrimEnd();
        }

        private void Update(long chatId, Action<ChatStats> change)
        {
            lock (_lock)
            {
                foreach (var state in new[] { _state, _month })
                {
                    if (!state.Chats.TryGetValue(chatId, out var stats))
                        state.Chats[chatId] = stats = new ChatStats();

                    change(stats);
                }
                _saver.MarkDirty();
            }
        }
    }
}
