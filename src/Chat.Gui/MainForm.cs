using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using Chat.Core;
using Chat.Core.Client;
using Chat.Core.Config;
using Chat.Core.Logging;
using Chat.Core.Messages;

namespace Chat.Gui;

/// <summary>
/// WinForms presentation layer over <see cref="ChatClient"/>.  All network
/// and file work happens on background threads; controls are only touched on
/// the UI thread through a bounded event queue polled by a WinForms timer.
/// </summary>
public sealed class MainForm : Form
{
    private const int MaxEventsPerPoll = 100;

    private readonly UiEventQueue _events = new();
    private readonly IDialogService _dialogs;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _keepaliveTimer;
    private readonly HashSet<string> _users = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _files = new(StringComparer.Ordinal);

    private readonly TextBox _hostBox;
    private readonly TextBox _portBox;
    private readonly TextBox _usernameBox;
    private readonly TextBox _downloadBox;
    private readonly TextBox _messageBox;
    private readonly Button _browseButton;
    private readonly Button _connectButton;
    private readonly Button _sendButton;
    private readonly Button _uploadButton;
    private readonly Button _downloadButton;
    private readonly Button _pingButton;
    private readonly RichTextBox _chatBox;
    private readonly ListBox _usersList;
    private readonly ListView _filesList;
    private readonly ToolStripStatusLabel _statusLabel;

    private ChatClient? _client;
    private string _state = "disconnected";
    private string _username;
    private bool _closing;
    private bool _keepaliveInFlight;

    public string ConnectionState => _state;
    public ChatClient? Client => _client;

    public MainForm(
        string host = ChatLimits.DefaultClientHost,
        int port = ChatLimits.DefaultPort,
        string username = "",
        string downloadDir = ChatLimits.DefaultDownloadDir,
        IDialogService? dialogs = null)
    {
        _dialogs = dialogs ?? new WinFormsDialogService();
        _username = username;
        Text = "Chat & File Transfer";
        // The layout is built in code with fixed sizes; designer auto-scaling
        // shrinks it on 125% DPI displays and clips the right-hand panels.
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(1080, 700);
        MinimumSize = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        StartPosition = FormStartPosition.CenterScreen;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        // Connection panel -------------------------------------------------
        var connection = new GroupBox
        {
            Text = "Connection",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Padding = new Padding(8),
            Margin = new Padding(8, 8, 8, 4),
        };
        var connectionTable = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 6,
            RowCount = 2,
        };
        connectionTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        connectionTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        connectionTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        connectionTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        connectionTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        connectionTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        connectionTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        connectionTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _hostBox = new TextBox { Text = host, Dock = DockStyle.Fill };
        _portBox = new TextBox
        {
            Text = port.ToString(CultureInfo.InvariantCulture),
            Dock = DockStyle.Fill,
        };
        _usernameBox = new TextBox { Text = username, Dock = DockStyle.Fill };
        _downloadBox = new TextBox { Text = downloadDir, Dock = DockStyle.Fill };
        _browseButton = new Button { Text = "Browse...", AutoSize = true };
        _connectButton = new Button { Text = "Connect", AutoSize = true };

        connectionTable.Controls.Add(Label("Host"), 0, 0);
        connectionTable.Controls.Add(_hostBox, 1, 0);
        connectionTable.Controls.Add(Label("Port"), 2, 0);
        connectionTable.Controls.Add(_portBox, 3, 0);
        connectionTable.Controls.Add(Label("Username"), 4, 0);
        connectionTable.Controls.Add(_usernameBox, 5, 0);

        connectionTable.Controls.Add(Label("Download folder"), 0, 1);
        connectionTable.Controls.Add(_downloadBox, 1, 1);
        connectionTable.SetColumnSpan(_downloadBox, 3);
        connectionTable.Controls.Add(_browseButton, 4, 1);
        connectionTable.Controls.Add(_connectButton, 5, 1);

        connection.Controls.Add(connectionTable);
        root.Controls.Add(connection, 0, 0);

        // Main split -------------------------------------------------------
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            Width = 1060,
            Height = 490,
            Panel1MinSize = 440,
            Panel2MinSize = 300,
            Margin = new Padding(8, 4, 8, 4),
        };
        split.SplitterDistance = 690;
        root.Controls.Add(split, 0, 1);

        // Chat panel -------------------------------------------------------
        var chatGroup = new GroupBox
        {
            Text = "Chat",
            Dock = DockStyle.Fill,
            Padding = new Padding(6),
        };
        var chatLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
        };
        chatLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        chatLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _chatBox = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            DetectUrls = false,
            HideSelection = false,
            WordWrap = true,
        };

        var inputPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 0),
        };
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _messageBox = new TextBox { Dock = DockStyle.Fill };
        _sendButton = new Button
        {
            Text = "Send",
            AutoSize = true,
            Margin = new Padding(6, 0, 0, 0),
        };
        inputPanel.Controls.Add(_messageBox, 0, 0);
        inputPanel.Controls.Add(_sendButton, 1, 0);

        chatLayout.Controls.Add(_chatBox, 0, 0);
        chatLayout.Controls.Add(inputPanel, 0, 1);
        chatGroup.Controls.Add(chatLayout);
        split.Panel1.Controls.Add(chatGroup);

        // Side panel -------------------------------------------------------
        var side = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
        };
        side.RowStyles.Add(new RowStyle(SizeType.Absolute, 160));
        side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var onlineGroup = new GroupBox
        {
            Text = "Online",
            Dock = DockStyle.Fill,
            Padding = new Padding(6),
        };
        _usersList = new ListBox
        {
            Dock = DockStyle.Fill,
            IntegralHeight = false,
        };
        onlineGroup.Controls.Add(_usersList);
        side.Controls.Add(onlineGroup, 0, 0);

        var filesGroup = new GroupBox
        {
            Text = "Shared files",
            Dock = DockStyle.Fill,
            Padding = new Padding(6),
        };
        var filesLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
        };
        filesLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        filesLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _filesList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            GridLines = true,
        };
        _filesList.Columns.Add("Name", 105);
        _filesList.Columns.Add("From", 50);
        _filesList.Columns.Add("Size", 80, HorizontalAlignment.Right);
        _filesList.Columns.Add("ID", 85);

        var buttons = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 0),
        };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));

        _uploadButton = new Button { Text = "Upload...", Dock = DockStyle.Fill };
        _downloadButton = new Button { Text = "Download", Dock = DockStyle.Fill };
        _pingButton = new Button { Text = "Ping", Dock = DockStyle.Fill };
        buttons.Controls.Add(_uploadButton, 0, 0);
        buttons.Controls.Add(_downloadButton, 1, 0);
        buttons.Controls.Add(_pingButton, 2, 0);

        filesLayout.Controls.Add(_filesList, 0, 0);
        filesLayout.Controls.Add(buttons, 0, 1);
        filesGroup.Controls.Add(filesLayout);
        side.Controls.Add(filesGroup, 0, 1);
        split.Panel2.Controls.Add(side);

        // Status bar -------------------------------------------------------
        var statusStrip = new StatusStrip { SizingGrip = false };
        _statusLabel = new ToolStripStatusLabel("Disconnected")
        {
            Spring = true,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        statusStrip.Items.Add(_statusLabel);
        root.Controls.Add(statusStrip, 0, 2);

        // Events -----------------------------------------------------------
        _browseButton.Click += (_, _) => BrowseDownloadDir();
        _connectButton.Click += (_, _) => ToggleConnection();
        _sendButton.Click += (_, _) => SendMessage();
        _messageBox.KeyDown += MessageKeyDown;
        _uploadButton.Click += (_, _) => UploadFile();
        _downloadButton.Click += (_, _) => DownloadSelected();
        _pingButton.Click += (_, _) => PingServer();
        _filesList.SelectedIndexChanged += (_, _) => UpdateButtons();
        _filesList.DoubleClick += (_, _) => DownloadSelected();
        FormClosing += OnFormClosing;

        _pollTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _pollTimer.Tick += (_, _) => PollEvents();
        _pollTimer.Start();

        _keepaliveTimer = new System.Windows.Forms.Timer { Interval = 10_000 };
        _keepaliveTimer.Tick += (_, _) => KeepaliveTick();

        SetState("disconnected");
        Append("system", "Welcome. Enter a server and username, then click Connect.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pollTimer?.Stop();
            _pollTimer?.Dispose();
            _keepaliveTimer?.Stop();
            _keepaliveTimer?.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Label Label(string text)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 6, 3, 3),
        };
    }

    // ------------------------------------------------------------------
    // State and controls
    // ------------------------------------------------------------------

    private void SetState(string state)
    {
        _state = state;
        var connected = state == "connected";
        var connecting = state == "connecting";

        var entryEnabled = !connected && !connecting;
        _hostBox.Enabled = entryEnabled;
        _portBox.Enabled = entryEnabled;
        _usernameBox.Enabled = entryEnabled;
        _downloadBox.Enabled = entryEnabled;
        _browseButton.Enabled = entryEnabled;

        if (connecting)
        {
            _connectButton.Text = "Connecting...";
            _connectButton.Enabled = false;
        }
        else if (connected)
        {
            _connectButton.Text = "Disconnect";
            _connectButton.Enabled = true;
        }
        else
        {
            _connectButton.Text = "Connect";
            _connectButton.Enabled = true;
        }

        _messageBox.Enabled = connected;
        _sendButton.Enabled = connected;
        UpdateButtons();

        _statusLabel.Text = connecting
            ? "Connecting..."
            : connected
                ? $"Connected as {_username}"
                : "Disconnected";
    }

    private void UpdateButtons()
    {
        var connected = _state == "connected" && _client is not null;
        _uploadButton.Enabled = connected;
        _pingButton.Enabled = connected;
        _downloadButton.Enabled = connected && _filesList.SelectedItems.Count > 0;
    }

    private void RefreshUsers()
    {
        _usersList.BeginUpdate();
        try
        {
            _usersList.Items.Clear();
            foreach (var name in _users.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                _usersList.Items.Add(name);
            }
        }
        finally
        {
            _usersList.EndUpdate();
        }
    }

    private void ClearFiles()
    {
        _filesList.Items.Clear();
        _files.Clear();
    }

    private void Append(string tag, string text)
    {
        var color = tag switch
        {
            "self_chat" => Color.FromArgb(0x0b, 0x53, 0x94),
            "presence" => Color.FromArgb(0x66, 0x66, 0x66),
            "file" => Color.FromArgb(0x0b, 0x6e, 0x4f),
            "error" => Color.FromArgb(0xb0, 0x00, 0x20),
            "system" => Color.FromArgb(0x55, 0x55, 0x55),
            _ => Color.FromArgb(0x11, 0x11, 0x11),
        };

        _chatBox.SelectionStart = _chatBox.TextLength;
        _chatBox.SelectionLength = 0;
        _chatBox.SelectionColor = color;
        _chatBox.AppendText(OneLine(text) + Environment.NewLine);
        _chatBox.SelectionColor = _chatBox.ForeColor;
        _chatBox.ScrollToCaret();
    }

    // ------------------------------------------------------------------
    // Connection lifecycle
    // ------------------------------------------------------------------

    private void ToggleConnection()
    {
        if (_state == "connected")
        {
            Disconnect();
        }
        else if (_state == "disconnected")
        {
            ConnectToServer();
        }
    }

    private void ConnectToServer()
    {
        var host = _hostBox.Text.Trim();
        var username = _usernameBox.Text.Trim();
        var portText = _portBox.Text.Trim();
        var downloadText = _downloadBox.Text.Trim();

        if (host.Length == 0)
        {
            _dialogs.ShowError("Connection", "Host is required.");
            return;
        }
        if (username.Length == 0)
        {
            _dialogs.ShowError("Connection", "Username is required.");
            return;
        }
        if (!int.TryParse(portText, out var port))
        {
            _dialogs.ShowError("Connection", "Port must be an integer.");
            return;
        }

        ClientConfig config;
        try
        {
            config = new ClientConfig(
                host: host,
                port: port,
                downloadDir: downloadText.Length == 0
                    ? ChatLimits.DefaultDownloadDir
                    : downloadText);
        }
        catch (ArgumentException ex)
        {
            _dialogs.ShowError("Connection", ex.Message);
            return;
        }

        _username = username;
        _users.Clear();
        RefreshUsers();
        ClearFiles();

        var client = new ChatClient(
            config,
            username,
            onEvent: (header, _) => _events.Post("message", header),
            onClose: error => _events.Post("closed", error));
        _client = client;
        SetState("connecting");
        Append("system", $"Connecting to {host}:{port} ...");

        var worker = new Thread(() =>
        {
            try
            {
                var welcome = client.Connect(timeout: 10.0);
                _events.Post("connected", welcome);
            }
            catch (Exception ex)
            {
                _events.Post("connect_error", ex);
            }
        })
        {
            IsBackground = true,
            Name = "gui-connect",
        };
        worker.Start();
    }

    private void Disconnect()
    {
        CancelKeepalive();
        var client = _client;
        _client = null;
        try
        {
            client?.Close();
        }
        catch (Exception ex)
        {
            Log.Exception("could not close client", ex);
        }
        _users.Clear();
        RefreshUsers();
        ClearFiles();
        SetState("disconnected");
        Append("system", "Disconnected.");
    }

    // ------------------------------------------------------------------
    // Test seams (the verification project is an InternalsVisibleTo friend)
    // ------------------------------------------------------------------

    internal void ConnectForTest(
        string host,
        int port,
        string username,
        string downloadDir)
    {
        _hostBox.Text = host;
        _portBox.Text = port.ToString(CultureInfo.InvariantCulture);
        _usernameBox.Text = username;
        _downloadBox.Text = downloadDir;
        ConnectToServer();
    }

    internal void DisconnectForTest() => Disconnect();

    internal void PumpForTest(int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            Application.DoEvents();
            PollEvents();
            Thread.Sleep(10);
        }
    }

    internal void ProcessPendingEventsForTest()
    {
        Application.DoEvents();
        PollEvents();
    }

    internal string ChatTextForTest => _chatBox.Text;

    private void OnFormClosing(object? sender, FormClosingEventArgs eventArgs)
    {
        if (_closing)
        {
            return;
        }
        _closing = true;
        _pollTimer.Stop();
        CancelKeepalive();

        var client = _client;
        _client = null;
        try
        {
            client?.Close();
        }
        catch (Exception ex)
        {
            Log.Exception("could not close client during shutdown", ex);
        }
    }

    // ------------------------------------------------------------------
    // Keepalive
    // ------------------------------------------------------------------

    private void StartKeepalive()
    {
        CancelKeepalive();
        _keepaliveInFlight = false;
        var client = _client;
        if (client is null)
        {
            return;
        }
        _keepaliveTimer.Interval = Math.Max(
            1000,
            (int)(client.Config.HeartbeatInterval.TotalMilliseconds));
        _keepaliveTimer.Start();
    }

    private void CancelKeepalive()
    {
        _keepaliveTimer.Stop();
        _keepaliveInFlight = false;
    }

    private void KeepaliveTick()
    {
        if (_closing || _state != "connected" || _client is null)
        {
            return;
        }
        if (_keepaliveInFlight)
        {
            return;
        }

        _keepaliveInFlight = true;
        var client = _client;
        var worker = new Thread(() =>
        {
            try
            {
                client.Ping(timeout: 5.0);
            }
            catch (Exception ex)
            {
                Log.Debug($"keepalive ping failed: {ex.Message}");
            }
            finally
            {
                _events.Post("keepalive_done");
            }
        })
        {
            IsBackground = true,
            Name = "gui-keepalive",
        };
        worker.Start();
    }

    // ------------------------------------------------------------------
    // Event pump
    // ------------------------------------------------------------------

    private void PollEvents()
    {
        if (_closing)
        {
            return;
        }

        var batch = new List<(string Kind, object? Payload)>();
        try
        {
            _events.Drain(batch, MaxEventsPerPoll);
            foreach (var (kind, payload) in batch)
            {
                HandleEvent(kind, payload);
            }
        }
        catch (Exception ex)
        {
            Log.Exception("GUI event handling failed", ex);
        }
    }

    private void HandleEvent(string kind, object? payload)
    {
        switch (kind)
        {
            case "message" when payload is JsonObject header:
                HandleMessage(header);
                break;
            case "connected" when payload is JsonObject welcome:
                HandleConnected(welcome);
                break;
            case "connect_error" when payload is Exception error:
                HandleConnectError(error);
                break;
            case "closed" when payload is ClientError error:
                HandleClosed(error);
                break;
            case "keepalive_done":
                _keepaliveInFlight = false;
                break;
            case "status":
                Append("system", payload?.ToString() ?? string.Empty);
                _statusLabel.Text = OneLine(payload?.ToString() ?? string.Empty);
                break;
            case "error":
                Append("error", payload?.ToString() ?? string.Empty);
                _statusLabel.Text = OneLine(payload?.ToString() ?? string.Empty);
                break;
            default:
                Log.Warn($"unknown GUI event {kind}");
                break;
        }
    }

    private void HandleConnected(JsonObject welcome)
    {
        if (_client is null || _closing)
        {
            return;
        }

        SetState("connected");
        var user = JsonHelpers.GetString(welcome, "user") ?? _username;
        _username = user;
        Append("system", $"Connected as {user}.");
        if (welcome.TryGetPropertyValue("users", out var usersNode) &&
            usersNode is JsonArray users)
        {
            foreach (var node in users)
            {
                if (node is not null)
                {
                    _users.Add(node.GetValue<string>());
                }
            }
            RefreshUsers();
        }
        _statusLabel.Text = $"Connected as {user}";
        _messageBox.Focus();
        StartKeepalive();
    }

    private void HandleConnectError(Exception error)
    {
        if (_client is null)
        {
            return;
        }

        CancelKeepalive();
        var client = _client;
        _client = null;
        try
        {
            client.Close();
        }
        catch (Exception ex)
        {
            Log.Exception("could not close failed client", ex);
        }

        SetState("disconnected");
        var message = ErrorText(error);
        Append("error", $"Connect failed: {message}");
        _statusLabel.Text = "Connection failed";
        _dialogs.ShowError("Connection failed", message);
    }

    private void HandleClosed(ClientError error)
    {
        if (_client is null)
        {
            return;
        }

        CancelKeepalive();
        var client = _client;
        _client = null;
        try
        {
            client.Close();
        }
        catch (Exception ex)
        {
            Log.Exception("could not close disconnected client", ex);
        }

        _users.Clear();
        RefreshUsers();
        ClearFiles();
        SetState("disconnected");
        Append("error", $"Disconnected: {ErrorText(error)}");
        _statusLabel.Text = "Disconnected";
    }

    // ------------------------------------------------------------------
    // Incoming protocol messages
    // ------------------------------------------------------------------

    private void HandleMessage(JsonObject header)
    {
        if (_client is null)
        {
            return;
        }

        var msgType = JsonHelpers.GetString(header, "type");
        switch (msgType)
        {
            case MessageTypes.Chat:
            {
                var stamp = FormatTimestamp(JsonHelpers.GetString(header, "ts"));
                var prefix = stamp.Length > 0 ? $"[{stamp}] " : string.Empty;
                var sender = OneLine(JsonHelpers.GetString(header, "from") ?? "?");
                var text = OneLine(JsonHelpers.GetString(header, "text") ?? string.Empty);
                var tag = sender == _username ? "self_chat" : "chat";
                Append(tag, $"{prefix}{sender}: {text}");
                break;
            }
            case MessageTypes.Presence:
            {
                var user = OneLine(JsonHelpers.GetString(header, "user") ?? "?");
                var @event = JsonHelpers.GetString(header, "event");
                string verb;
                if (@event == PresenceEvents.Join)
                {
                    _users.Add(user);
                    verb = "joined";
                }
                else if (@event == PresenceEvents.Leave)
                {
                    _users.Remove(user);
                    verb = "left";
                }
                else
                {
                    verb = OneLine(@event ?? string.Empty);
                }
                RefreshUsers();
                Append("presence", $"* {user} {verb}");
                break;
            }
            case MessageTypes.FileAvailable:
            {
                var transferId = JsonHelpers.GetString(header, "transfer_id") ?? string.Empty;
                var filename = OneLine(JsonHelpers.GetString(header, "filename") ?? "?");
                var sender = OneLine(JsonHelpers.GetString(header, "from") ?? "?");
                var size = FormatSize(JsonHelpers.GetInt64(header, "size"));
                var shortId = transferId.Length <= 8 ? transferId : transferId[..8];
                if (transferId.Length > 0)
                {
                    _files[transferId] = header;
                    if (_filesList.Items.ContainsKey(transferId) &&
                        _filesList.Items[transferId] is { } item)
                    {
                        item.SubItems[0].Text = filename;
                        item.SubItems[1].Text = sender;
                        item.SubItems[2].Text = size;
                        item.SubItems[3].Text = shortId;
                    }
                    else
                    {
                        var created = new ListViewItem(
                            new[] { filename, sender, size, shortId })
                        {
                            Name = transferId,
                        };
                        _filesList.Items.Add(created);
                    }
                }
                Append(
                    "file",
                    $"[file] {sender} shared '{filename}' ({size}) id={shortId}");
                _statusLabel.Text = $"File available: {filename}";
                break;
            }
            case MessageTypes.Error:
                Append(
                    "error",
                    $"[error] {JsonHelpers.GetString(header, "code") ?? "error"}: " +
                    $"{JsonHelpers.GetString(header, "detail") ?? string.Empty}");
                break;
            case MessageTypes.ServerShutdown:
                Append(
                    "system",
                    $"[server] shutting down: " +
                    $"{JsonHelpers.GetString(header, "reason") ?? string.Empty}");
                break;
            default:
                Append("system", $"[{msgType}]");
                break;
        }
    }

    // ------------------------------------------------------------------
    // Commands
    // ------------------------------------------------------------------

    private void MessageKeyDown(object? sender, KeyEventArgs eventArgs)
    {
        if (eventArgs.KeyCode == Keys.Enter)
        {
            eventArgs.SuppressKeyPress = true;
            SendMessage();
        }
    }

    private void SendMessage()
    {
        if (_state != "connected" || _client is null)
        {
            return;
        }

        var text = _messageBox.Text.Trim();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            _client.SendChat(text);
        }
        catch (ClientError ex)
        {
            Append("error", $"[chat] failed: {ex.Detail}");
            return;
        }
        _messageBox.Clear();
        _messageBox.Focus();
    }

    private void BrowseDownloadDir()
    {
        var current = _downloadBox.Text.Trim();
        var chosen = _dialogs.ChooseFolder(
            current.Length == 0 ? "." : current);
        if (!string.IsNullOrEmpty(chosen))
        {
            _downloadBox.Text = chosen;
        }
    }

    private void UploadFile()
    {
        if (_state != "connected" || _client is null)
        {
            return;
        }

        var chosen = _dialogs.OpenFile();
        if (string.IsNullOrEmpty(chosen))
        {
            return;
        }

        long size;
        try
        {
            size = new FileInfo(chosen).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.ShowError("Upload", $"Cannot read {chosen}: {ex.Message}");
            return;
        }

        var client = _client;
        var name = Path.GetFileName(chosen);
        Append("system", $"[upload] sending {name} ({FormatSize(size)}) ...");
        _statusLabel.Text = $"Uploading {name} ...";

        var worker = new Thread(() =>
        {
            try
            {
                var result = client.UploadFile(chosen);
                var shortId = result.TransferId.Length <= 8
                    ? result.TransferId
                    : result.TransferId[..8];
                _events.Post("status", $"[upload] stored {name} id={shortId}");
            }
            catch (Exception ex)
            {
                _events.Post("error", $"[upload] failed: {ErrorText(ex)}");
            }
        })
        {
            IsBackground = true,
            Name = "gui-upload",
        };
        worker.Start();
    }

    private void DownloadSelected()
    {
        if (_state != "connected" || _client is null)
        {
            return;
        }

        if (_filesList.SelectedItems.Count == 0)
        {
            _statusLabel.Text = "Select a shared file first";
            return;
        }

        var selected = _filesList.SelectedItems[0];
        var transferId = selected.Name;
        var filename = selected.SubItems[0].Text;
        var destDir = _downloadBox.Text.Trim();
        if (destDir.Length == 0)
        {
            destDir = ChatLimits.DefaultDownloadDir;
        }

        var client = _client;
        Append(
            "system",
            $"[download] requesting {(filename.Length > 0 ? filename : ShortId(transferId))} ...");
        _statusLabel.Text = "Downloading ...";

        var worker = new Thread(() =>
        {
            try
            {
                var path = client.DownloadFile(
                    transferId,
                    destDir: destDir,
                    filename: filename.Length > 0 ? filename : null);
                _events.Post("status", $"[download] saved {path}");
            }
            catch (Exception ex)
            {
                _events.Post("error", $"[download] failed: {ErrorText(ex)}");
            }
        })
        {
            IsBackground = true,
            Name = "gui-download",
        };
        worker.Start();
    }

    private void PingServer()
    {
        if (_state != "connected" || _client is null)
        {
            return;
        }

        var client = _client;
        _statusLabel.Text = "Pinging ...";
        var worker = new Thread(() =>
        {
            var started = Environment.TickCount64;
            try
            {
                client.Ping(timeout: 5.0);
                var elapsed = Environment.TickCount64 - started;
                _events.Post("status", $"[pong] {elapsed:F1} ms");
            }
            catch (Exception ex)
            {
                _events.Post("error", $"[ping] failed: {ErrorText(ex)}");
            }
        })
        {
            IsBackground = true,
            Name = "gui-ping",
        };
        worker.Start();
    }

    // ------------------------------------------------------------------
    // Formatting
    // ------------------------------------------------------------------

    private static string ShortId(string value)
        => value.Length <= 8 ? value : value[..8];

    private static string ErrorText(Exception error)
        => error is ClientError clientError ? clientError.Detail : error.Message;

    private static string OneLine(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character == '\t')
            {
                builder.Append("    ");
            }
            else if (char.IsControl(character))
            {
                builder.Append(' ');
            }
            else
            {
                builder.Append(character);
            }
        }
        return builder.ToString();
    }

    private static string FormatSize(long? size)
    {
        if (size is null || size.Value < 0)
        {
            return "?";
        }

        double value = size.Value;
        foreach (var unit in new[] { "B", "KiB", "MiB", "GiB", "TiB" })
        {
            if (value < 1024 || unit == "TiB")
            {
                return unit == "B"
                    ? $"{size.Value} B"
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"{value:F1} {unit}");
            }
            value /= 1024;
        }
        return $"{size.Value} B";
    }

    private static string FormatTimestamp(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }
        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return parsed.ToLocalTime().ToString(
                "HH:mm:ss",
                CultureInfo.InvariantCulture);
        }
        return OneLine(value);
    }
}
