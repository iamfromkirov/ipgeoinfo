using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace IpInfo;

static class Program
{
    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);

    [STAThread]
    static void Main()
    {
        // Одна копия на пользователя: Mutex определяет, что программа уже запущена,
        // событие передаёт уже работающей копии просьбу показать окно.
        using var mutex = new Mutex(true, @"Local\IpInfo.SingleInstance", out bool createdNew);
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IpInfo.ShowWindow");

        if (!createdNew)
        {
            AllowSetForegroundWindow(-1);      // разрешить первой копии выйти на передний план (ASFW_ANY)
            showEvent.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(showEvent));
    }
}

// Checking - идёт проверка, Unknown - определить не удалось
enum IpState { Checking, Unknown, Stable, Unstable }

// Что запустило серию проверок
enum SeriesTrigger { Startup, NetworkChange, AddressChange }

class MainForm : Form
{
    // Лёгкий сервис только для проверки адреса (без суточного лимита).
    const string IpUrl = "https://api.ipify.org";
    // Подробные данные (страна, город, провайдер...). Публичный API ограничен 1000 запросов в сутки,
    // поэтому он вызывается только в начале серии и по кнопке «Обновить».
    const string DetailsUrl = "https://ipinfo.io/json";
    const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36";

    const int SeriesChecks = 3;                                   // всего проверок в серии
    static readonly TimeSpan SeriesDelay = TimeSpan.FromSeconds(5);   // пауза перед 2-й и 3-й
    static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1); // периодическая проверка
    // VPN шлёт события смены сети несколько секунд подряд - ждём, пока они утихнут
    static readonly TimeSpan NetworkSettleDelay = TimeSpan.FromSeconds(3);
    // Первое уведомление («подключение изменилось») не чаще одного раза за это время
    static readonly TimeSpan FirstNoticeCooldown = TimeSpan.FromSeconds(20);

    static readonly string[] Fields = { "ip", "hostname", "city", "region", "country", "org" };

    readonly Dictionary<string, Label> values = new();
    readonly Button refreshButton = new();
    readonly Label status = new();        // справа от кнопки: время проверки, ошибки
    readonly Label stateLabel = new();    // «IP стабильный» / «IP нестабилен»
    readonly NotifyIcon tray = new();
    readonly System.Windows.Forms.Timer minuteTimer = new();

    IpState ipState = IpState.Checking;
    string? lastIp;
    string? lastCountry;
    string lastError = "";
    volatile bool exiting;
    CancellationTokenSource? cts;
    int networkChangeId;
    DateTime lastFirstNotice = DateTime.MinValue;

    public MainForm(EventWaitHandle showEvent)
    {
        Text = "IP Info";
        var appIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        Icon = appIcon;
        ClientSize = new Size(350, 315);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        ShowInTaskbar = false;                   // значка на панели задач нет, только трей
        StartPosition = FormStartPosition.CenterScreen;

        var table = new TableLayoutPanel
        {
            Location = new Point(10, 10),
            Size = new Size(330, 190),
            ColumnCount = 2,
            RowCount = Fields.Length
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var boldFont = new Font("Arial", 10, FontStyle.Bold);
        var normalFont = new Font("Arial", 10);

        for (int i = 0; i < Fields.Length; i++)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));

            var name = new Label
            {
                Text = char.ToUpper(Fields[i][0]) + Fields[i][1..] + ":",
                Font = boldFont,
                AutoSize = true,
                Margin = new Padding(3, 5, 3, 5)
            };
            var value = new Label
            {
                Text = "...",
                Font = normalFont,
                AutoSize = true,
                MaximumSize = new Size(220, 0),
                Margin = new Padding(3, 5, 3, 5)
            };
            values[Fields[i]] = value;
            table.Controls.Add(name, 0, i);
            table.Controls.Add(value, 1, i);
        }

        refreshButton.Text = "Обновить";
        refreshButton.Location = new Point(10, 210);
        refreshButton.Size = new Size(110, 30);
        refreshButton.Click += async (_, _) => await CheckOnceAsync(manual: true);

        status.Location = new Point(130, 217);
        status.AutoSize = true;
        status.MaximumSize = new Size(210, 0);
        status.ForeColor = Color.Gray;

        stateLabel.Location = new Point(10, 255);
        stateLabel.AutoSize = true;
        stateLabel.MaximumSize = new Size(330, 0);
        stateLabel.Font = new Font("Arial", 9, FontStyle.Bold);
        stateLabel.ForeColor = Color.Gray;
        stateLabel.Text = "Проверка IP...";

        Controls.Add(table);
        Controls.Add(refreshButton);
        Controls.Add(status);
        Controls.Add(stateLabel);

        // ----- значок в трее -----
        var menu = new ContextMenuStrip();
        menu.Items.Add("Показать окно", null, (_, _) => ShowWindow());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());

        tray.Icon = appIcon ?? SystemIcons.Application;
        tray.Text = "IP Info";
        tray.ContextMenuStrip = menu;                       // правый клик: меню с пунктом «Выход»
        tray.Visible = true;
        tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowWindow();    // левый клик: показать окно
        };
        tray.BalloonTipClicked += (_, _) => ShowWindow();

        // Свернуть = спрятать в трей; крестик тоже прячет в трей (выход только через меню)
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                Hide();
                WindowState = FormWindowState.Normal;
            }
        };
        FormClosing += (_, e) =>
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };
        FormClosed += (_, _) => Cleanup();

        // ----- проверка раз в минуту -----
        minuteTimer.Interval = (int)CheckInterval.TotalMilliseconds;
        minuteTimer.Tick += async (_, _) =>
        {
            if (exiting) return;
            try { await CheckOnceAsync(manual: false); }
            catch (Exception ex) { SetInfo("Ошибка: " + ex.Message, Color.Firebrick); }
        };

        // ----- запуск и реакция на смену сети -----
        Shown += async (_, _) => await RunSeriesAsync(SeriesTrigger.Startup);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;

        // ----- попытка запуска второй копии: показать окно этой копии -----
        var showListener = new Thread(() =>
        {
            while (true)
            {
                showEvent.WaitOne();
                if (exiting) break;
                try
                {
                    if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(ShowWindow));
                }
                catch (InvalidOperationException) { }       // форма закрывается
            }
        })
        { IsBackground = true, Name = "ShowWindowListener" };
        showListener.Start();
    }

    // ---------- окно и выход ----------

    void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        // Windows иногда не отдаёт фокус окну из фона - кратковременный TopMost выводит его поверх остальных
        TopMost = true;
        TopMost = false;
        Activate();
    }

    void ExitApp()
    {
        exiting = true;
        Cleanup();
        Application.Exit();
    }

    void Cleanup()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        minuteTimer.Stop();
        cts?.Cancel();
        tray.Visible = false;       // иначе значок «призраком» остаётся в трее до наведения мыши
        tray.Dispose();
    }

    // Всплывающее сообщение показывается всегда: и когда окно на экране, и когда оно в трее
    void Notify(string text, ToolTipIcon icon)
    {
        if (exiting) return;
        tray.BalloonTipTitle = "IP Info";
        tray.BalloonTipText = text;
        tray.BalloonTipIcon = icon;
        tray.ShowBalloonTip(5000);
    }

    // ---------- смена сети ----------

    void OnNetworkChanged(object? sender, EventArgs e)
    {
        // Событие приходит из фонового потока и повторяется пачкой (особенно при включении/выключении VPN)
        if (exiting || !IsHandleCreated || IsDisposed) return;
        try
        {
            BeginInvoke(new Action(async () =>
            {
                try
                {
                    // Сеть меняется: остановить минутный опрос и отменить текущую проверку,
                    // чтобы они не мешали и не давали лишних уведомлений
                    minuteTimer.Stop();
                    cts?.Cancel();

                    int id = ++networkChangeId;
                    await Task.Delay(NetworkSettleDelay);   // дождаться, пока события утихнут
                    if (id != networkChangeId || exiting || IsDisposed) return;

                    await RunSeriesAsync(SeriesTrigger.NetworkChange);
                }
                catch (Exception ex) { SetInfo("Ошибка: " + ex.Message, Color.Firebrick); }
            }));
        }
        catch (InvalidOperationException) { }               // форма уже закрыта
    }

    static string DescribeNetwork()
    {
        try
        {
            var names = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                         && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.Name)
                .Take(4)
                .ToList();
            return names.Count > 0 ? "Активные: " + string.Join(", ", names) : "Активных подключений нет";
        }
        catch
        {
            return "";
        }
    }

    // ---------- серия проверок ----------

    // 1-й запрос: ipinfo.io (адрес + страна) -> уведомление о смене (адаптер, IP, страна).
    // 2-й и 3-й: api.ipify.org с паузой 5 с -> сверка трёх адресов -> уведомление (IP, страна, результат).
    async Task RunSeriesAsync(SeriesTrigger trigger)
    {
        minuteTimer.Stop();
        var token = StartOperation();
        refreshButton.Enabled = false;

        if (trigger != SeriesTrigger.Startup)
        {
            // Данные прежнего подключения больше не актуальны
            lastIp = null;
            lastCountry = null;
        }
        if (trigger == SeriesTrigger.NetworkChange)
        {
            foreach (var label in values.Values) label.Text = "...";
        }
        SetState(IpState.Checking, "Проверка стабильности IP...", Color.Gray);

        // --- 1-й запрос: ipinfo.io ---
        SetInfo("Запрос данных...", Color.Gray);
        var details = await RetryAsync<Dictionary<string, string>>(GetDetailsAsync, token, 2);
        if (token.IsCancellationRequested) return;

        string? firstIp = details?["ip"];
        if (details == null)                                   // ipinfo недоступен (сеть ещё не готова, лимит) - хотя бы IP
        {
            firstIp = await RetryAsync<string>(GetIpAsync, token, 2);
            if (token.IsCancellationRequested) return;
        }

        if (firstIp == null)
        {
            SetState(IpState.Unknown, "Нет связи - IP не определён", Color.Red);
            SetInfo("Ошибка: " + lastError, Color.Firebrick);
            if (trigger != SeriesTrigger.Startup) Notify("Нет связи: IP не определён", ToolTipIcon.Warning);
            FinishOperation();
            return;
        }

        if (details != null)
        {
            ShowData(details);
            lastCountry = details["country"];
        }
        else
        {
            ShowIpOnly(firstIp);
        }
        lastIp = firstIp;
        UpdateTray();

        // Первое уведомление - не чаще одного раза за FirstNoticeCooldown,
        // иначе серия событий VPN даёт несколько одинаковых сообщений
        if (trigger != SeriesTrigger.Startup && DateTime.UtcNow - lastFirstNotice > FirstNoticeCooldown)
        {
            lastFirstNotice = DateTime.UtcNow;
            string header = trigger == SeriesTrigger.NetworkChange
                ? "Сетевое подключение изменилось"
                : "IP-адрес изменился";
            string countryNow = lastCountry ?? "определяется...";
            Notify($"{header}\n{DescribeNetwork()}\nIP: {firstIp}\nСтрана: {countryNow}", ToolTipIcon.Info);
        }

        // --- 2-й и 3-й запросы: api.ipify.org через 5 секунд ---
        var ips = new List<string> { firstIp };
        for (int i = 2; i <= SeriesChecks; i++)
        {
            SetInfo($"Проверка {i}/{SeriesChecks} через {SeriesDelay.TotalSeconds:0} с...", Color.Gray);
            try { await Task.Delay(SeriesDelay, token); }
            catch (OperationCanceledException) { return; }       // запущена более новая операция

            string? ip = await RetryAsync<string>(GetIpAsync, token, 2);   // 2 попытки: сеть может быть ещё не готова
            if (token.IsCancellationRequested) return;
            if (ip != null) ips.Add(ip);
        }

        // --- страна не определилась с первого раза: повторить запрос к ipinfo ---
        if (details == null)
        {
            SetInfo("Запрос страны...", Color.Gray);
            details = await RetryAsync<Dictionary<string, string>>(GetDetailsAsync, token, 2);
            if (token.IsCancellationRequested) return;
            if (details != null)
            {
                ShowData(details);
                lastCountry = details["country"];
            }
        }
        string country = lastCountry ?? "N/A";

        // --- сверка адресов ---
        string current = ips[^1];
        lastIp = current;
        var chain = Chain(ips);
        string shown = string.Join(" → ", chain);
        string verdict;
        ToolTipIcon icon = ToolTipIcon.Info;
        bool notify = trigger != SeriesTrigger.Startup;     // при запуске - только если нестабилен

        if (ips.Count < 2)
        {
            SetState(IpState.Unknown,
                $"IP: {current}\nответил 1 из {SeriesChecks}, стабильность не определена", Color.Gray);
            verdict = "стабильность не определена";
        }
        else if (chain.Count == 1)
        {
            string note = ips.Count < SeriesChecks ? $" (ответов {ips.Count} из {SeriesChecks})" : "";
            SetState(IpState.Stable, $"IP стабильный\n{current}{note}", Color.Green);
            verdict = "IP стабилен";
        }
        else
        {
            SetState(IpState.Unstable, $"IP нестабилен\n{shown}", Color.Red);
            verdict = "IP нестабилен";
            icon = ToolTipIcon.Warning;
            notify = true;
        }

        if (notify)
            Notify($"IP: {shown}\nСтрана: {country}\n{verdict}", icon);

        SetInfo("Проверено: " + DateTime.Now.ToLongTimeString() + (details == null ? " (детали недоступны)" : ""),
                Color.Gray);
        FinishOperation();
    }

    void FinishOperation()
    {
        refreshButton.Enabled = true;
        if (!exiting) minuteTimer.Start();
    }

    // ---------- одиночная проверка ----------

    async Task CheckOnceAsync(bool manual)
    {
        var token = StartOperation();
        SetInfo("Загрузка...", Color.Gray);

        if (!manual)
        {
            // Раз в минуту: только ipify. Адрес не изменился - ничего не показываем (только строка статуса в окне).
            string? current = await RetryAsync<string>(GetIpAsync, token, 2);
            if (token.IsCancellationRequested) return;

            if (current == null)
            {
                SetState(IpState.Unknown, "Нет связи - IP не определён", Color.Red);
                SetInfo("Ошибка: " + lastError, Color.Firebrick);
                return;
            }

            if (lastIp != null && current == lastIp)
            {
                SetState(IpState.Stable, $"IP стабильный\n{current}", Color.Green);
                SetInfo("Проверено: " + DateTime.Now.ToLongTimeString(), Color.Gray);
                return;
            }

            await RunSeriesAsync(SeriesTrigger.AddressChange);    // адрес изменился: ipinfo + ещё 2 проверки
            return;
        }

        // Кнопка «Обновить»: полные данные
        var details = await RetryAsync<Dictionary<string, string>>(GetDetailsAsync, token, 3);
        if (token.IsCancellationRequested) return;

        string? ip = details?["ip"];
        if (details == null)                                      // ipinfo недоступен - хотя бы узнать IP
        {
            ip = await RetryAsync<string>(GetIpAsync, token, 2);
            if (token.IsCancellationRequested) return;
        }

        if (ip == null)
        {
            SetState(IpState.Unknown, "Нет связи - IP не определён", Color.Red);
            SetInfo("Ошибка: " + lastError, Color.Firebrick);
            return;
        }

        if (details != null)
        {
            lastCountry = details["country"];
            ShowData(details);
        }
        else
        {
            lastCountry = null;
            ShowIpOnly(ip);
        }
        EvaluateIp(ip);

        SetInfo("Проверено: " + DateTime.Now.ToLongTimeString() + (details == null ? " (детали недоступны)" : ""),
                Color.Gray);
    }

    // Сравнивает адрес с предыдущей проверкой (ручное обновление): тот же - стабильный, другой - нестабилен.
    void EvaluateIp(string ip)
    {
        string? oldIp = lastIp;
        IpState oldState = ipState;
        lastIp = ip;

        if (oldIp == null)
        {
            SetState(IpState.Checking, $"IP: {ip}\nстабильность проверяется", Color.Gray);
        }
        else if (ip == oldIp)
        {
            SetState(IpState.Stable, $"IP стабильный\n{ip}", Color.Green);
            if (oldState == IpState.Unstable) Notify($"IP снова стабильный: {ip}", ToolTipIcon.Info);
        }
        else
        {
            SetState(IpState.Unstable, $"IP нестабилен\n{oldIp} → {ip}", Color.Red);
            if (oldState != IpState.Unstable) Notify($"IP нестабилен: {oldIp} → {ip}", ToolTipIcon.Warning);
        }
    }

    // ---------- сеть ----------

    static HttpClient CreateClient(bool browserUserAgent = false)
    {
        // Новый клиент на каждый запрос: нет старых соединений после смены VPN
        var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) })
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        if (browserUserAgent)
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        return http;
    }

    static async Task<string> GetIpAsync(CancellationToken token)
    {
        using var http = CreateClient();
        string text = (await http.GetStringAsync(IpUrl, token)).Trim();
        if (!IPAddress.TryParse(text, out _))
            throw new FormatException("ответ не похож на IP-адрес");
        return text;
    }

    static async Task<Dictionary<string, string>> GetDetailsAsync(CancellationToken token)
    {
        using var http = CreateClient(browserUserAgent: true);
        string json = await http.GetStringAsync(DetailsUrl, token);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var data = new Dictionary<string, string>();
        foreach (var field in Fields)
        {
            string text = "N/A";
            if (root.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.String)
                text = el.GetString() ?? "N/A";
            data[field] = text;
        }
        return data;
    }

    // До N попыток; null - если не удалось или операцию отменили (смотрите token)
    async Task<T?> RetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken token, int attempts)
        where T : class
    {
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                return await action(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                lastError = Describe(ex);
                if (attempt == attempts) return null;

                SetInfo($"Повтор ({attempt}/{attempts})...", Color.Gray);
                try { await Task.Delay(1500, token); }
                catch (OperationCanceledException) { return null; }
            }
        }
        return null;
    }

    static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => "превышено время ожидания",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "превышен лимит запросов (HTTP 429)",
        HttpRequestException { StatusCode: not null } h => $"HTTP {(int)h.StatusCode!.Value}",
        HttpRequestException h => h.InnerException?.Message ?? h.Message,
        _ => ex.Message
    };

    // ---------- вспомогательное ----------

    CancellationToken StartOperation()
    {
        cts?.Cancel();                    // новая операция отменяет предыдущую незавершённую
        cts = new CancellationTokenSource();
        return cts.Token;
    }

    static List<string> Chain(List<string> ips)
    {
        // Подряд идущие одинаковые адреса схлопываются: a, a, b -> a → b
        var result = new List<string>();
        foreach (var ip in ips)
            if (result.Count == 0 || result[^1] != ip) result.Add(ip);
        return result;
    }

    void ShowData(Dictionary<string, string> data)
    {
        foreach (var field in Fields)
            values[field].Text = data.TryGetValue(field, out var v) ? v : "N/A";
    }

    void ShowIpOnly(string ip)
    {
        foreach (var field in Fields)
            values[field].Text = field == "ip" ? ip : "N/A";
    }

    void SetInfo(string text, Color color)
    {
        status.ForeColor = color;
        status.Text = text;
    }

    void SetState(IpState state, string text, Color color)
    {
        ipState = state;
        stateLabel.ForeColor = color;
        stateLabel.Text = text;
        UpdateTray();
    }

    // Подсказка у значка: IP, страна, (статус)
    void UpdateTray()
    {
        string word = ipState switch
        {
            IpState.Stable => "стабилен",
            IpState.Unstable => "нестабилен",
            IpState.Unknown => "не определён",
            _ => "проверка"
        };

        string tip;
        if (lastIp == null)
        {
            tip = $"IP Info: {word}";
        }
        else
        {
            string country = string.IsNullOrEmpty(lastCountry) ? "" : " " + lastCountry;
            tip = $"IP Info: {lastIp}{country} ({word})";
        }
        tray.Text = tip.Length <= 63 ? tip : tip[..63];        // у подсказки значка лимит 63 символа
    }
}
