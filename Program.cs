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
        refreshButton.Click += async (_, _) => await LoadInfoAsync();

        status.Location = new Point(146, 238);
        status.AutoSize = true;
        status.ForeColor = Muted;
        status.Font = new Font("Segoe UI", 9);

        Controls.Add(table);
        Controls.Add(refreshButton);
        Controls.Add(status);

        Shown += async (_, _) => await LoadInfoAsync();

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
            await Task.Delay(2000);
            if (id == networkChangeId && !IsDisposed)
                await LoadInfoAsync();
        }));
    }

    async Task LoadInfoAsync()
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        status.ForeColor = Muted;
        status.Text = "Загрузка...";

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var http = new HttpClient(new SocketsHttpHandler
                { ConnectTimeout = TimeSpan.FromSeconds(5) })
                { Timeout = TimeSpan.FromSeconds(8) };

                string json = await http.GetStringAsync("https://ipinfo.io/json", token);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                foreach (var field in Fields)
                {
                    string text = "N/A";
                    if (root.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.String)
                        text = el.GetString() ?? "N/A";
                    values[field].Text = text;
                }

                status.ForeColor = Color.FromArgb(106, 200, 140);
                status.Text = "Обновлено: " + DateTime.Now.ToLongTimeString();
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (attempt == 3)
                {
                    status.ForeColor = Color.FromArgb(235, 110, 110);
                    status.Text = "Ошибка: " + ex.Message;
                    return;
                }
                status.Text = $"Повтор ({attempt}/3)...";
                try { await Task.Delay(1500, token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
