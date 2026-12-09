using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace IpInfo;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

class MainForm : Form
{
    static readonly string[] Fields = { "ip", "hostname", "city", "region", "country", "org" };
    static readonly Color Bg     = Color.FromArgb(24, 26, 32);
    static readonly Color Accent = Color.FromArgb(86, 156, 255);
    static readonly Color Muted  = Color.FromArgb(140, 148, 165);
    static readonly Color Ok     = Color.FromArgb(106, 200, 140);
    static readonly Color Err    = Color.FromArgb(235, 110, 110);

    const int ChecksPerSeries = 5;                                        // 5 проверок в серии
    static readonly TimeSpan CheckInterval  = TimeSpan.FromSeconds(3);    // между проверками
    static readonly TimeSpan SeriesInterval = TimeSpan.FromMinutes(1);    // между сериями
    static readonly TimeSpan NetDebounce    = TimeSpan.FromSeconds(2);    // антидребезг сети

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromSeconds(15) // чтобы не держать старое соединение после смены сети
    })
    { Timeout = TimeSpan.FromSeconds(8) };

    readonly Dictionary<string, Label> values = new();
    readonly Button refreshButton = new();
    readonly Label status = new();
    CancellationTokenSource? cts;
    int networkChangeId;

    public MainForm()
    {
        Text = "IP Info";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        ClientSize = new Size(360, 290);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10);
        TopMost = true;

        var table = new TableLayoutPanel
        {
            Location = new Point(14, 14),
            Size = new Size(332, 204),
            ColumnCount = 2,
            RowCount = Fields.Length,
            BackColor = Color.Transparent
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var bold = new Font("Segoe UI", 10, FontStyle.Bold);
        var mono = new Font("Consolas", 10, FontStyle.Bold);

        for (int i = 0; i < Fields.Length; i++)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            table.Controls.Add(new Label
            {
                Text = char.ToUpper(Fields[i][0]) + Fields[i][1..] + ":",
                Font = bold, ForeColor = Muted, AutoSize = true, Margin = new Padding(3, 6, 3, 6)
            }, 0, i);

            var value = new Label
            {
                Text = "...",
                Font = Fields[i] == "ip" ? mono : new Font("Segoe UI", 10),
                ForeColor = Fields[i] == "ip" ? Accent : Color.White,
                AutoSize = true,
                MaximumSize = new Size(225, 0),
                Margin = new Padding(3, 6, 3, 6)
            };
            values[Fields[i]] = value;
            table.Controls.Add(value, 1, i);
        }

        refreshButton.Text = "Обновить";
        refreshButton.Location = new Point(14, 230);
        refreshButton.Size = new Size(120, 32);
        refreshButton.FlatStyle = FlatStyle.Flat;
        refreshButton.FlatAppearance.BorderSize = 0;
        refreshButton.BackColor = Accent;
        refreshButton.ForeColor = Color.White;
        refreshButton.Font = bold;
        refreshButton.Cursor = Cursors.Hand;
        refreshButton.Click += (_, _) => RestartMonitoring();

        status.Location = new Point(146, 238);
        status.AutoSize = true;
        status.ForeColor = Muted;
        status.Font = new Font("Segoe UI", 9);

        Controls.Add(table);
        Controls.Add(refreshButton);
        Controls.Add(status);

        Shown += (_, _) => RestartMonitoring();
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        FormClosed += (_, _) =>
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            cts?.Cancel();
        };
    }

    void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (!IsHandleCreated || IsDisposed) return;
        BeginInvoke(new Action(async () =>
        {
            int id = ++networkChangeId;
            try { await Task.Delay(NetDebounce); } catch { return; }
            if (id == networkChangeId && !IsDisposed)
                RestartMonitoring();   // смена сети -> новая серия из 5 проверок
        }));
    }

    void RestartMonitoring()
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        _ = MonitorLoopAsync(cts.Token);
    }

    async Task MonitorLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await RunSeriesAsync(token);
                await Task.Delay(SeriesInterval, token); // далее — каждую минуту
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task RunSeriesAsync(CancellationToken token)
    {
        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int success = 0;
        string? lastError = null;

        for (int i = 1; i <= ChecksPerSeries; i++)
        {
            token.ThrowIfCancellationRequested();
            status.ForeColor = Muted;
            status.Text = $"Проверка {i}/{ChecksPerSeries}...";

            try
            {
                var data = await GetInfoAsync(token);
                foreach (var f in Fields) values[f].Text = data[f];
                if (data["ip"] != "N/A") ips.Add(data["ip"]);
                success++;
                lastError = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { lastError = ex.Message; }

            if (i < ChecksPerSeries)
                await Task.Delay(CheckInterval, token);
        }

        if (success == 0)
        {
            status.ForeColor = Err;
            status.Text = "Ошибка: " + lastError;
            return;
        }

        if (ips.Count > 1)
        {
            status.ForeColor = Err;
            status.Text = "IP нестабилен";
        }
        else
        {
            status.ForeColor = Ok;
            status.Text = "IP стабильный";
        }
    }

    static async Task<Dictionary<string, string>> GetInfoAsync(CancellationToken token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://ipinfo.io/json");
        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var resp = await Http.SendAsync(req, token);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(token);

        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, string>();
        foreach (var f in Fields)
            result[f] = doc.RootElement.TryGetProperty(f, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() ?? "N/A"
                : "N/A";
        return result;
    }
}
