using System.Windows.Forms;

namespace Chat.Gui;

public sealed class WinFormsDialogService : IDialogService
{
    public string? OpenFile()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Upload file",
            CheckFileExists = true,
            Multiselect = false,
        };
        return dialog.ShowDialog() == DialogResult.OK ? dialog.FileName : null;
    }

    public string? ChooseFolder(string initialDirectory)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose download folder",
            InitialDirectory = initialDirectory,
            UseDescriptionForTitle = true,
        };
        return dialog.ShowDialog() == DialogResult.OK
            ? dialog.SelectedPath
            : null;
    }

    public void ShowError(string title, string message)
    {
        MessageBox.Show(
            message,
            title,
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
