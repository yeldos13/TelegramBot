using AnikiChatBot.Modules;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace AnikiChatBot
{
    public class BotWorker : BackgroundService
    {
        private const string RunningMarkerFile = "running.flag";
        private static readonly TimeSpan YtDlpUpdateInterval = TimeSpan.FromHours(24);

        private const string RestartRequestedFile = "restart-requested.txt";

        private readonly IConfiguration _config;

        private readonly DateTime _startedAt = DateTime.Now;

        private HashSet<long> _allowedChatIds = new();
        private long _mainChatId;

        public static List<long> ParseChatIds(string raw) =>
            raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(long.Parse).ToList();

        private OwnerNotifier _notifier = null!;
        private readonly StatsService _stats = new StatsService();
        private readonly MuteStore _mutes = new MuteStore();
        private readonly HelpModule _helpModule = new HelpModule();
        private readonly ChatSettingsModule _chatSettings = new ChatSettingsModule();
        private WarnModule _warnModule = null!;
        private readonly SteamGiveawaysModule _steamModule = new SteamGiveawaysModule();
        private readonly WeatherModule _weatherModule = new WeatherModule();
        private SpamModule _spamModule = null!;
        private NewcomerLinksModule _newcomerModule = null!;
        private readonly FunModule _funModule;
        private readonly QuoteModule _quoteModule = new QuoteModule();
        private CurrencyModule _currencyModule = null!;
        private MediaModule _mediaModule = null!;
        private RepeaterModule _repeaterModule = null!;
        private MembersModule _membersModule = null!;
        private RandomGifModule _gifModule = null!;
        private WelcomeModule _welcomeModule = null!;
        private CaptchaModule _captchaModule = null!;

        public BotWorker(IConfiguration config)
        {
            _config = config;
            _funModule = new FunModule(_stats, mutes: _mutes);
        }

        private void FlushAll()
        {
            _stats.Flush();
            _repeaterModule?.Flush();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                FlushAll();
                try { File.Delete(RunningMarkerFile); } catch { }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Fatal] {ex}");
                FlushAll();

                if (_notifier != null)
                    await _notifier.NotifyNowAsync($"Бот упал и будет перезапущен:\n{ex.Message}", TimeSpan.FromSeconds(10));

                Environment.Exit(1);
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            _stopping = ct;
            bool crashedLastTime = File.Exists(RunningMarkerFile);
            File.WriteAllText(RunningMarkerFile, DateTime.Now.ToString("O"));

            var token = _config["BotToken"]
                ?? throw new Exception("Cant find BotToken in appsettings.json");

            var rawChatIds = _config["AllowedChatIds"]
                ?? throw new Exception("Cant find AllowedChatIds in appsettings.json");

            var chatIds = ParseChatIds(rawChatIds);
            _mainChatId = chatIds.FirstOrDefault();
            _allowedChatIds = chatIds.ToHashSet();

            var exchangeApiKey = _config["ExchangeApiKey"]
                ?? throw new Exception("Cant find ExchangeApiKey in appsettings.json");

            var botClient = new TelegramBotClient(token);

            _notifier = new OwnerNotifier(_config["OwnerUsername"]);
            _notifier.Attach(botClient);

            _membersModule = new MembersModule(_config["OwnerUsername"], _stats);
            _spamModule = new SpamModule(_config["OwnerUsername"], _mutes, _stats, _notifier.IsOwner);
            _newcomerModule = new NewcomerLinksModule(_notifier, stats: _stats);
            _warnModule = new WarnModule(_mutes);
            _captchaModule = new CaptchaModule(_notifier, (chatId, userId) => _mutes.List(chatId).Any(m => m.UserId == userId));

            MediaModule.CleanupTempFiles();

            _currencyModule = new CurrencyModule(Modules.Media.MediaHttp.Client, exchangeApiKey, _notifier, _stats);
            _repeaterModule = new RepeaterModule(_stats);
            _gifModule = new RandomGifModule(
                _config["GifsFolder"] ?? "gifs",
                RandomGifModule.ParseChance(_config["RandomGifChance"], 0.01),
                TimeSpan.FromMinutes(10));

            _welcomeModule = new WelcomeModule(
                _config["WelcomeVideo"] ?? "welcome.mp4",
                _config["FfmpegPath"] ?? @"C:\FFMPEG\bin\ffmpeg.exe",
                _config["WelcomeFont"] ?? @"C:\Windows\Fonts\segoeuib.ttf");
            if (!_welcomeModule.Enabled)
                Console.WriteLine("[Welcome] Нет видео, шрифта или ffmpeg — приветствие выключено");

            _mediaModule = new MediaModule(
                ytDlpPath: _config["YtDlpPath"] ?? @"C:\YTDLP\yt-dlp.exe",
                ffmpegPath: _config["FfmpegPath"] ?? @"C:\FFMPEG\bin\ffmpeg.exe",
                cookiesFile: _config["CookiesFile"],
                jsRuntimePath: _config["JsRuntimePath"] ?? @"C:\DENO\deno.exe",
                notifier: _notifier,
                stats: _stats);

            var me = await WaitForTelegramAsync(() => botClient.GetMe(ct), ct);

            await botClient.DropPendingUpdates(ct);

            botClient.StartReceiving(
                updateHandler: HandleUpdateAsync,
                errorHandler: HandlePollingErrorAsync,
                receiverOptions: new ReceiverOptions { AllowedUpdates = [UpdateType.Message, UpdateType.ChatMember, UpdateType.CallbackQuery] },
                cancellationToken: ct
            );

            _membersModule.SetBotId(me.Id);
            _helpModule.SetBotUsername(me.Username);
            _newcomerModule.SetBotUsername(me.Username);
            _chatSettings.SetBotUsername(me.Username);
            _warnModule.SetBotUsername(me.Username);
            _spamModule.SetBotUsername(me.Username);
            _funModule.SetBotUsername(me.Username);
            _quoteModule.SetBotUsername(me.Username);
            _repeaterModule.SetBotUsername(me.Username);
            _weatherModule.SetBotUsername(me.Username);
            _currencyModule.SetBotUsername(me.Username);

            await RunModuleAsync("Commands", () => botClient.SetMyCommands(
                [HelpModule.Command, .. FunModule.Commands, .. QuoteModule.Commands, .. RepeaterModule.Commands, .. WeatherModule.Commands, .. CurrencyModule.Commands, .. ChatSettingsModule.Commands, .. WarnModule.Commands],
                scope: new Telegram.Bot.Types.BotCommandScopeAllGroupChats(), cancellationToken: ct));
            Console.WriteLine($"Bot @{me.Username} started. Allowed chats count: {_allowedChatIds.Count}, replies: {_repeaterModule.Count}");

            if (!_notifier.HasOwner)
                Console.WriteLine($"[Notifier] Владелец ещё не известен — пусть напишет @{me.Username} /start в личку");

            if (crashedLastTime)
                _notifier.Notify("restart", "Бот перезапустился после сбоя. Подробности — в логе за сегодня.");

            if (File.Exists(RestartRequestedFile))
            {
                File.Delete(RestartRequestedFile);
                _notifier.Notify("restart-done", "✅ Перезапущен по команде.");
            }

            await await Task.WhenAny(UpdateYtDlpLoopAsync(ct), WeeklyReportLoopAsync(botClient, ct), CookieCheckLoopAsync(ct), CaptchaLoopAsync(botClient, ct), BackupLoopAsync(ct),
                DailyPostsLoopAsync(botClient, ct), SteamGiveawaysLoopAsync(botClient, ct));
        }

        public static readonly TimeSpan MorningRatesWindow = TimeSpan.FromHours(3);
        private static readonly TimeSpan SteamCheckInterval = TimeSpan.FromHours(12);
        private readonly Dictionary<(long ChatId, bool Monthly), string> _pendingReports = new();
        private CancellationToken _stopping;

        public static TimeOnly ParseTime(string? value, TimeOnly fallback) =>
            TimeOnly.TryParse(value, CultureInfo.InvariantCulture, out var time) ? time : fallback;

        private static readonly string[] WeekdayNames = ["вс", "пн", "вт", "ср", "чт", "пт", "сб"];

        public static string MorningPhotoPath(string folder, DayOfWeek day) =>
            Path.Combine(folder, WeekdayNames[(int)day] + ".jpg");

        public static bool IsInWindow(TimeOnly now, TimeOnly start, TimeSpan window) =>
            now >= start && now - start < window;

        private async Task DailyPostsLoopAsync(ITelegramBotClient bot, CancellationToken ct)
        {
            var ratesTime = ParseTime(_config["MorningRatesTime"], new TimeOnly(9, 0));

            while (true)
            {
                var now = DateTime.Now;
                var today = DateOnly.FromDateTime(now);
                var time = TimeOnly.FromDateTime(now);

                if (IsInWindow(time, ratesTime, MorningRatesWindow) && _currencyModule.IsMorningPostDue(today))
                {
                    await RunModuleAsync("MorningRates", async () =>
                    {
                        if (await _currencyModule.BuildMorningRatesAsync() is not { } morning)
                            return;

                        string photo = MorningPhotoPath(_config["MorningPhotosFolder"] ?? "weekdays", today.DayOfWeek);
                        if (File.Exists(photo))
                        {
                            await using var stream = File.OpenRead(photo);
                            await bot.SendPhoto(_mainChatId, InputFile.FromStream(stream, "morning.jpg"), caption: morning, cancellationToken: ct);
                        }
                        else
                            await bot.SendMessage(_mainChatId, morning, cancellationToken: ct);
                        _currencyModule.MarkMorningPosted(today);
                        Console.WriteLine("[Currency] Утренние курсы отправлены");
                    });
                }

                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
        }

        public static async Task<T> WaitForTelegramAsync<T>(Func<Task<T>> request, CancellationToken ct,
            Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            delay ??= Task.Delay;
            var wait = TimeSpan.FromSeconds(5);
            var started = DateTime.Now;

            while (true)
            {
                try
                {
                    var result = await request();
                    if (DateTime.Now - started > TimeSpan.FromSeconds(1))
                        Console.WriteLine($"[Startup] Связь с Telegram появилась через {(DateTime.Now - started).TotalSeconds:0} с");
                    return result;
                }
                catch (RequestException ex) when (ex is not ApiRequestException)
                {
                    Console.Error.WriteLine($"[Startup] Нет связи с Telegram ({ex.InnerException?.Message ?? ex.Message}), повтор через {wait.TotalSeconds:0} с");
                    await delay(wait, ct);
                    wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 60));
                }
            }
        }

        private async Task WeeklyReportLoopAsync(ITelegramBotClient bot, CancellationToken ct)
        {
            while (true)
            {
                var now = DateTime.Now;
                if (_stats.IsReportDue(now))
                {
                    var periodStart = _stats.PeriodStart;

                    foreach (long chatId in _allowedChatIds)
                        _pendingReports[(chatId, false)] = StatsService.BuildReport(
                            _stats.GetChat(chatId), periodStart, now, _config["OwnerUsername"]);
                    _stats.StartNewPeriod(now);
                }

                if (_stats.IsMonthReportDue(now))
                {
                    var monthStart = _stats.MonthStart;

                    foreach (long chatId in _allowedChatIds)
                        _pendingReports[(chatId, true)] = StatsService.BuildReport(
                            _stats.GetMonthChat(chatId), monthStart, now, _config["OwnerUsername"], "месяца");
                    _stats.StartNewMonth(now);
                }

                foreach (var (key, report) in _pendingReports.ToList())
                    await RunModuleAsync("Report", async () =>
                    {
                        string kind = key.Monthly ? "Месячный" : "Недельный";
                        try
                        {
                            await bot.SendMessage(key.ChatId, report, cancellationToken: ct);
                            Console.WriteLine($"[Stats] {kind} отчёт отправлен в чат {key.ChatId}");
                        }
                        catch (ApiRequestException ex)
                        {
                            Console.Error.WriteLine($"[Stats] {kind} отчёт в чат {key.ChatId} не принят Telegram, пропускаю: {ex.Message}");
                            _notifier.Notify($"report:{key.ChatId}", $"{kind} отчёт в чат {key.ChatId} не отправлен: {ex.Message}");
                        }
                        _pendingReports.Remove(key);
                    });

                await Task.Delay(TimeSpan.FromMinutes(10), ct);
            }
        }

        public static List<ChatId> SteamTargets(string? configured, IEnumerable<long> allowedChatIds)
        {
            if (string.IsNullOrWhiteSpace(configured))
                return allowedChatIds.Select(id => new ChatId(id)).ToList();

            string chat = configured.Trim();
            return [long.TryParse(chat, out long id) ? new ChatId(id) : new ChatId(chat.StartsWith('@') ? chat : "@" + chat)];
        }

        private async Task SteamGiveawaysLoopAsync(ITelegramBotClient bot, CancellationToken ct)
        {
            var targets = SteamTargets(_config["SteamGiveawaysChat"], _allowedChatIds);

            await Task.Delay(TimeSpan.FromMinutes(1), ct);
            while (true)
            {
                await RunModuleAsync("Steam", async () =>
                {
                    foreach (var app in await _steamModule.FindNewGiveawaysAsync(ct))
                    {
                        Console.WriteLine($"[Steam] Раздача: {app.Name} ({app.Link})");
                        if (await _steamModule.AnnounceAsync(bot, targets, app, _config["OwnerUsername"], ct))
                            _steamModule.MarkAnnounced(app.Id);
                        else
                            _notifier.Notify("steam-send", $"Не удалось отправить раздачу Steam «{app.Name}» в {string.Join(", ", targets)}. Попробую снова через {SteamCheckInterval.TotalHours:0} ч.");
                    }
                });
                await Task.Delay(SteamCheckInterval, ct);
            }
        }

        private async Task CookieCheckLoopAsync(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
            while (true)
            {
                await RunModuleAsync("Cookies", () => _mediaModule.CheckInstagramCookiesAsync(ct));
                await Task.Delay(TimeSpan.FromHours(24), ct);
            }
        }

        private async Task UpdateYtDlpLoopAsync(CancellationToken ct)
        {
            while (true)
            {
                await _mediaModule.UpdateYtDlpAsync(ct);
                await Task.Delay(YtDlpUpdateInterval, ct);
            }
        }

        private void HandleJoins(ITelegramBotClient bot, Update update, long chatId, CancellationToken ct)
        {
            _newcomerModule.HandleJoins(update);
            if (_chatSettings.IsOn(chatId, ChatSettingsModule.Captcha))
                _captchaModule.HandleJoins(bot, update, ct);
            else if (_chatSettings.IsOn(chatId, ChatSettingsModule.Welcome))
                _welcomeModule.HandleJoins(bot, update, ct);
        }

        private void OnCaptchaPassed(ITelegramBotClient bot, Chat chat, User user, CancellationToken ct)
        {
            if (_chatSettings.IsOn(chat.Id, ChatSettingsModule.Welcome))
                _welcomeModule.Welcome(bot, chat, user, ct);
        }

        private async Task CaptchaLoopAsync(ITelegramBotClient bot, CancellationToken ct)
        {
            while (true)
            {
                await RunModuleAsync("Captcha", () => _captchaModule.KickExpiredAsync(bot, ct));
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }

        private async Task BackupLoopAsync(CancellationToken ct)
        {
            while (true)
            {
                await RunModuleAsync("Backup", () =>
                {
                    if (Backup.Run(AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "backups"), DateTime.Now) is { } dir)
                        Console.WriteLine($"[Backup] Сохранил данные в {dir}");
                    return Task.CompletedTask;
                });
                await Task.Delay(TimeSpan.FromHours(1), ct);
            }
        }

        private async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken ct)
        {
            if (update.ChatMember is { } change)
            {
                if (_allowedChatIds.Contains(change.Chat.Id))
                {
                    HandleJoins(bot, update, change.Chat.Id, ct);
                    await RunModuleAsync("Members", () => _membersModule.HandleMembersUpdate(bot, update, ct));
                }
                return;
            }

            if (update.CallbackQuery is { Message: { } callbackMessage } query)
            {
                if (_allowedChatIds.Contains(callbackMessage.Chat.Id))
                {
                    if (!await HandledByAsync("Captcha", () => _captchaModule.HandleCallback(bot, query, (chat, user) => OnCaptchaPassed(bot, chat, user, ct), ct)))
                        await RunModuleAsync("Quote", () => _quoteModule.HandleCallback(bot, query, ct));
                }
                return;
            }

            if (update.Message is not { } message)
                return;

            if (_notifier.TryRegisterOwner(message))
            {
                await RunModuleAsync("Owner", () => HandleOwnerCommandAsync(bot, message, ct));
                return;
            }

            if (!_allowedChatIds.Contains(message.Chat.Id))
            {
                if (message.Chat.Type is ChatType.Group or ChatType.Supergroup && message.LeftChatMember == null)
                    await RunModuleAsync("Leave", () => LeaveChatAsync(bot, message.Chat, ct));
                return;
            }

            if (message.LeftChatMember != null)
            {
                await RunModuleAsync("Members", () => _membersModule.HandleMembersUpdate(bot, update, ct));
                return;
            }

            if (message.NewChatMembers is { Length: > 0 })
            {
                HandleJoins(bot, update, message.Chat.Id, ct);
                return;
            }

            if (await HandledByAsync("Spam", () => _spamModule.HandleMessage(bot, message, ct))
                || await HandledByAsync("Newcomer", () => _newcomerModule.HandleMessage(bot, message, ct)))
                return;

            if (message.From is { IsBot: false } author)
                _stats.RecordMessage(message.Chat.Id, author.Id, Users.DisplayName(author));

            _quoteModule.Remember(message);

            if (await HandledByAsync("Moderation", () => _spamModule.HandleModerationCommand(bot, message, ct))
                || await HandledByAsync("Trust", () => _newcomerModule.HandleCommand(bot, message, ct))
                || await HandledByAsync("Help", () => _helpModule.HandleCommand(bot, message, ct))
                || await HandledByAsync("Settings", () => _chatSettings.HandleCommand(bot, message, ct))
                || await HandledByAsync("Warn", () => _warnModule.HandleCommand(bot, message, ct))
                || await HandledByAsync("Fun", () => _funModule.HandleCommand(bot, message, ct))
                || await HandledByAsync("Quote", () => _quoteModule.HandleCommand(bot, message, ct))
                || await HandledByAsync("Repeater", () => _repeaterModule.HandleCommand(bot, message, ct))
                || await HandledByAsync("Weather", () => Task.FromResult(_weatherModule.HandleMessage(bot, message, ct))))
                return;

            await RunModuleAsync("Currency", () => _currencyModule.HandleCurrencyCommand(bot, update, ct));
            await RunModuleAsync("Media", () => _mediaModule.HandleMediaCommand(bot, update, ct));
            if (_chatSettings.IsOn(message.Chat.Id, ChatSettingsModule.Replies))
                await RunModuleAsync("Repeater", () => _repeaterModule.HandleRepeaterCommand(bot, update, ct));
            if (!_repeaterModule.IsOptedOut(message.From) && _chatSettings.IsOn(message.Chat.Id, ChatSettingsModule.Gifs))
                await RunModuleAsync("Gif", () => _gifModule.HandleMessage(bot, message, ct));
        }

        private async Task HandleOwnerCommandAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
        {
            string command = message.Text?.Split(' ', '@')[0].ToLowerInvariant() ?? "";
            string args = message.Text?.Split(' ', 2).ElementAtOrDefault(1)?.Trim() ?? "";

            const string commands =
                "/status — состояние бота\n" +
                "/log — последние 30 строк лога (/log 80 — больше)\n" +
                "/restart — перезапустить бота\n" +
                "/trust id — снять с новичка ограничение на ссылки\n" +
                "В чате: /mutelist — кого замьютил бот, /unmute — снять мут, /trust — ответом снять ограничение на ссылки";

            if (command == "/restart")
            {
                await RestartAsync(bot, message.Chat.Id, ct);
                return;
            }

            string reply = command switch
            {
                "/start" => "Привет! Сюда буду присылать уведомления об ошибках бота.\n\n" + commands,
                "/status" => await BuildStatusAsync(ct),
                "/trust" => _newcomerModule.TrustText(long.TryParse(args, out long trustId) ? trustId : null),
                "/log" => FileLog.ReadTail(Path.Combine(AppContext.BaseDirectory, "logs"), ParseLogLines(args)),
                _ => "Команды:\n" + commands
            };

            await bot.SendMessage(message.Chat.Id, reply, cancellationToken: ct);
        }

        private async Task RestartAsync(ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            if (!Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
            {
                await bot.SendMessage(chatId, "Бот запущен не как служба — перезапусти его вручную.", cancellationToken: ct);
                return;
            }

            await bot.SendMessage(chatId, "♻️ Перезапускаюсь…", cancellationToken: ct);
            File.WriteAllText(RestartRequestedFile, DateTime.Now.ToString("O"));

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                "-NoProfile -Command \"Start-Sleep 2; Restart-Service AnikiChatBot -Force\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }

        public static int ParseLogLines(string args) =>
            int.TryParse(args, out int n) && n > 0 ? Math.Min(n, 200) : 30;

        private async Task<string> BuildStatusAsync(CancellationToken ct)
        {
            var lines = new List<string>
            {
                $"✅ Работает {FormatUptime(DateTime.Now - _startedAt)} (с {_startedAt:dd.MM HH:mm})",
                $"Режим: {(Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService() ? "служба Windows" : "консоль")}",
                $"Чатов: {_allowedChatIds.Count}, автоответов: {_repeaterModule.Count}",
                $"Медиа: отправлено {_mediaModule.SentCount}, ошибок {_mediaModule.FailedCount}",
            };

            if (_mediaModule.LastError is { } lastError)
                lines.Add($"Последняя ошибка: {lastError}");

            lines.Add(_currencyModule.LastRatesUpdateUtc == DateTime.MinValue
                ? "Курсы: ещё не загружались"
                : $"Курсы обновлены: {_currencyModule.LastRatesUpdateUtc.ToLocalTime():dd.MM HH:mm}");

            lines.Add($"Недельный отчёт: {StatsService.NextReportTime(_stats.PeriodStart):dd.MM HH:mm}");
            lines.Add($"Месячный отчёт: {StatsService.NextMonthReportTime(_stats.MonthStart):dd.MM HH:mm}");
            lines.Add($"yt-dlp: {await _mediaModule.GetYtDlpVersionAsync(ct)}");
            lines.Add(_mediaModule.LastCookieCheck is { } check
                ? $"Cookies Instagram: {check.Status switch
                {
                    Modules.Media.YtDlp.CookieStatus.Valid => "✅ работают",
                    Modules.Media.YtDlp.CookieStatus.Invalid => "❌ сессия истекла",
                    Modules.Media.YtDlp.CookieStatus.NotConfigured => "не настроены",
                    _ => "не удалось проверить"
                }} (проверено {check.At:dd.MM HH:mm})"
                : "Cookies Instagram: ещё не проверялись");

            return string.Join("\n", lines);
        }

        public static string FormatUptime(TimeSpan uptime)
        {
            if (uptime.TotalDays >= 1)
                return $"{(int)uptime.TotalDays} д {uptime.Hours} ч";
            if (uptime.TotalHours >= 1)
                return $"{uptime.Hours} ч {uptime.Minutes} мин";
            return $"{Math.Max(1, uptime.Minutes)} мин";
        }

        private async Task<bool> HandledByAsync(string name, Func<Task<bool>> action)
        {
            bool handled = false;
            await RunModuleAsync(name, async () => handled = await action());
            return handled;
        }

        private async Task LeaveChatAsync(ITelegramBotClient bot, Chat chat, CancellationToken ct)
        {
            string owner = _config["OwnerUsername"] is { Length: > 0 } username ? $": @{username.TrimStart('@')}" : ".";
            try
            {
                await bot.SendMessage(chat.Id, $"Бот не поддерживается в этом чате. Свяжитесь с разработчиком{owner}", cancellationToken: ct);
                await bot.LeaveChat(chat.Id, ct);
            }
            catch (ApiRequestException ex) when (ex.Message.Contains("not a member"))
            {
                return;
            }
            Console.WriteLine($"[Leave] Вышел из неразрешённого чата {chat.Id} «{chat.Title}»");
            _notifier.Notify($"leave:{chat.Id}", $"🚪 Меня добавили в «{chat.Title}» (id {chat.Id}) — его нет в AllowedChatIds, вышел.");
        }

        private async Task RunModuleAsync(string name, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[{name}] {ex.Message}");
                _notifier.Notify($"module:{name}", $"Ошибка в модуле {name}: {ex.Message}");
            }
        }

        private int _pollingFailures;
        private DateTime _lastPollingFailure = DateTime.MinValue;
        private static readonly TimeSpan PollingFailureReset = TimeSpan.FromMinutes(5);

        public static TimeSpan PollingRetryDelay(int failures) =>
            TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Clamp(failures - 1, 0, 10))));

        private async Task HandlePollingErrorAsync(ITelegramBotClient bot, Exception ex, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            if (now - _lastPollingFailure > PollingFailureReset)
                _pollingFailures = 0;
            _lastPollingFailure = now;
            _pollingFailures++;

            var delay = PollingRetryDelay(_pollingFailures);

            string errorMessage = ex switch
            {
                ApiRequestException apiEx => $"[Polling] Telegram API: [{apiEx.ErrorCode}] {apiEx.Message}",
                RequestException requestEx => $"[Polling] Нет связи с Telegram: {requestEx.InnerException?.Message ?? requestEx.Message}",
                _ => ex.ToString()
            };
            Console.Error.WriteLine($"{errorMessage} (повтор через {delay.TotalSeconds:0} с)");

            if (ex is ApiRequestException { ErrorCode: < 500 } api)
                _notifier.Notify($"polling:{api.ErrorCode}", $"Ошибка Telegram API: [{api.ErrorCode}] {api.Message}");

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
