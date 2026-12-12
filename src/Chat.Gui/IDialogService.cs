namespace Chat.Gui;

/// <summary>
/// Abstraction over the standard dialogs so the form can be driven by tests
/// without opening real modal windows.
/// </summary>
public interface IDialogService
{
    string? OpenFile();
    string? ChooseFolder(string initialDirectory);
    void ShowError(string title, string message);
}
