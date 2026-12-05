using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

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

    readonly Dictionary<string, Label> values = new();
    readonly Button refreshButton = new();
    readonly Label status = new();

    CancellationTokenSource? cts;
    int networkChangeId;

    public MainForm()
    {
        Text = "IP Info";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        ClientSize = new Size(380, 320);
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true; // Всегда поверх всех окон
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(30, 30, 30);

        // --- Верхняя панель (Заголовок) ---
        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 36,
            BackColor = Color.FromArgb(45, 45, 48)
        };

        var titleLabel = new Label
        {
            Text = "IP Info",
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            ForeColor = Color.White,
            Location = new Point(12, 9),
            AutoSize = true
        };

        var closeBtn = new Button
        {
            Text = "✕",
            Font = new Font("Segoe UI", 10),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = Color.White,
            Size = new Size(36, 36),
            Dock = DockStyle.Right,
            FlatAppearance = 
            {
                BorderSize = 0,
                MouseOverBackColor = Color.FromArgb(232, 17, 35),
                MouseDownBackColor = Color.FromArgb(197, 11, 26)
            },
            Cursor = Cursors.Hand
        };
        closeBtn.Click += (_, _) => Close();

        headerPanel.Controls.Add(closeBtn);
        headerPanel.Controls.Add(titleLabel);

        // --- Основной контент ---
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = Fields.Length,
            BackColor = Color.Transparent,
            Padding = new Padding(20, 15, 20, 15)
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var normalFont = new Font("Segoe UI", 9, FontStyle.Regular);
        var boldFont = new Font("Segoe UI", 10, FontStyle.Bold);

        for (int i = 0; i < Fields.Length; i++)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));

            var name = new Label
            {
                Text = char.ToUpper(Fields[i][0]) + Fields[i][1..] + ":",
                Font = normalFont,
                ForeColor = Color.FromArgb(160, 160, 160),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0)
            };
            
            var value = new Label
            {
                Text = "...",
                Font = boldFont,
                ForeColor = Color.White,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0),
                AutoEllipsis = true
            };
            values[Fields[i]] = value;
            
            table.Controls.Add(name, 0, i);
            table.Controls.Add(value, 1, i);
        }

        // --- Нижняя панель ---
        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 60,
            BackColor = Color.FromArgb(30, 30, 30),
            Padding = new Padding(20, 0, 20, 15)
        };

        refreshButton.Text = "Обновить";
        refreshButton.Font = new Font("Segoe UI", 9, FontStyle.Bold);
        refreshButton.FlatStyle = FlatStyle.Flat;
        refreshButton.BackColor = Color.FromArgb(0, 120, 215); // Акцентный синий
        refreshButton.ForeColor = Color.White;
        refreshButton.Size = new Size(110, 34);
        refreshButton.Location = new Point(20, 13);
        refreshButton.FlatAppearance.BorderSize = 0;
        refreshButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(0, 108, 190);
        refreshButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(0, 90, 158);
        refreshButton.Cursor = Cursors.Hand;
        refreshButton.Click += async (_, _) => await LoadInfoAsync();

        status.Text = "Готово";
        status.Font = new Font("Segoe UI", 8);
        status.ForeColor = Color.FromArgb(160, 160, 160);
        status.Location = new Point(145, 20);
        status.AutoSize = true;

        bottomPanel.Controls.Add(refreshButton);
        bottomPanel.Controls.Add(status);

        // Добавление элементов на форму
        Controls.Add(table);
        Controls.Add(bottomPanel);
        Controls.Add(headerPanel);

        Shown += async (_, _) => await LoadInfoAsync();

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        FormClosed += (_, _) =>
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            cts?.Cancel();
        };
    }

    // Позволяет перетаскивать форму без стандартной рамки за верхнюю панель
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x0084) // WM_NCHITTEST
        {
            int x = m.LParam.ToInt32() & 0xFFFF;
            int y = (m.LParam.ToInt32() >> 16) & 0xFFFF;
            Point pos = PointToClient(new Point(x, y));
            
            // Разрешаем перетаскивание в области заголовка, исключая кнопку закрытия
            if (pos.Y <= 36 && pos.X < this.ClientSize.Width - 36)
            {
                m.Result = (IntPtr)2; // HTCAPTION
            }
        }
    }

    void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (!IsHandleCreated || IsDisposed) return;

        BeginInvoke(new Action(async () =>
        {
            int id = ++networkChangeId;
            await Task.Delay(2000); // Ожидание стабилизации сети/VPN
            if (id == networkChangeId && !IsDisposed)
                await LoadInfoAsync();
        }));
    }

    async Task LoadInfoAsync()
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        status.ForeColor = Color.FromArgb(160, 160, 160);
        status.Text = "Загрузка...";
        refreshButton.Enabled = false;

        try
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    using var http = new HttpClient(new SocketsHttpHandler
                    {
                        ConnectTimeout = TimeSpan.FromSeconds(5)
                    })
                    { Timeout = TimeSpan.FromSeconds(8) };

                    string json = await http.GetStringAsync("https://ipinfo.io/json", token);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    foreach (var field in Fields)
                    {
                        string text = "N/A";
                        if (root.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.String)
                            text = el.GetString() ?? "N/A";
                        
                        if (values.TryGetValue(field, out var lbl))
                            lbl.Text = text;
                    }

                    status.ForeColor = Color.FromArgb(108, 203, 95); // Зелёный при успехе
                    status.Text = "Обновлено: " + DateTime.Now.ToLongTimeString();
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (attempt == 3)
                    {
                        status.ForeColor = Color.FromArgb(232, 17, 35); // Красный при ошибке
                        status.Text = "Ошибка: " + ex.Message;
                        return;
                    }
                    status.Text = $"Повтор ({attempt}/3)...";
                    try { await Task.Delay(1500, token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
        finally
        {
            refreshButton.Enabled = true;
        }
    }
}
