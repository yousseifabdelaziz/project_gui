using System.Windows.Forms;
using Chat.Core.Client;
using Chat.Gui;

namespace Chat.Verification;

internal static class GuiChecks
{
    public static void Run()
    {
        Program.Section("gui: WinForms construction and live connection");

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                RunSuite();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(60)))
        {
            throw new AssertionException("GUI suite did not finish within 60 s");
        }
        if (failure is not null)
        {
            throw new AssertionException($"GUI suite crashed: {failure}");
        }
    }

    private static void RunSuite()
    {
        using var server = ServerFixture.Start();
        var root = TestUtil.TempDir("gui");
        var guiDownloads = Path.Combine(root, "gui-downloads");
        var bobDownloads = Path.Combine(root, "bob-downloads");
        Directory.CreateDirectory(guiDownloads);

        var bob = new ChatClient(
            server.ClientConfig(bobDownloads),
            "bob");
        var dialogs = new RecordingDialogs();
        MainForm? form = null;

        try
        {
            bob.Connect();

            form = new MainForm(
                "127.0.0.1",
                server.Port,
                "",
                guiDownloads,
                dialogs);

            Program.Check("GUI form constructs with the expected title", () =>
            {
                Program.Equal("Chat & File Transfer", form.Text);
                Program.True(form.ClientSize.Width >= 800, "form width");
            });

            Program.Check("GUI connects and enters the connected state", () =>
            {
                form.ConnectForTest(
                    "127.0.0.1",
                    server.Port,
                    "gui-user",
                    guiDownloads);

                var deadline = Environment.TickCount64 + 10000;
                while (form.ConnectionState != "connected" &&
                       Environment.TickCount64 < deadline)
                {
                    form.ProcessPendingEventsForTest();
                    Thread.Sleep(15);
                }

                Program.Equal("connected", form.ConnectionState);
                Program.NotNull(form.Client, "GUI client");
                Program.True(dialogs.Errors.Count == 0, "unexpected dialog error");
            });

            Program.Check("GUI receives and renders a chat message", () =>
            {
                bob.SendChat("hello gui");
                var deadline = Environment.TickCount64 + 5000;
                while (!form.ChatTextForTest.Contains(
                           "bob: hello gui",
                           StringComparison.Ordinal) &&
                       Environment.TickCount64 < deadline)
                {
                    form.ProcessPendingEventsForTest();
                    Thread.Sleep(15);
                }
                Program.True(
                    form.ChatTextForTest.Contains("bob: hello gui", StringComparison.Ordinal),
                    "chat text was not rendered");
            });

            Program.Check("GUI disconnects cleanly", () =>
            {
                form.DisconnectForTest();
                form.ProcessPendingEventsForTest();
                Program.Equal("disconnected", form.ConnectionState);
                Program.True(form.Client is null, "client cleared");
            });
        }
        finally
        {
            form?.Dispose();
            bob.Close();
            TestUtil.Cleanup(root);
        }
    }

    private sealed class RecordingDialogs : Chat.Gui.IDialogService
    {
        public List<(string Title, string Message)> Errors { get; } = new();

        public string? OpenFile() => null;

        public string? ChooseFolder(string initialDirectory) => null;

        public void ShowError(string title, string message)
            => Errors.Add((title, message));
    }
}
