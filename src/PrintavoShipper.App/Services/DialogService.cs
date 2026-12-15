using System.Windows;

namespace PrintavoShipper.App.Services;

public class DialogService : IDialogService
{
    public async Task<bool> ConfirmAsync(string title, string message)
    {
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = title,
            Content = message,
            PrimaryButtonText = "Yes",
            CloseButtonText = "Cancel",
            Owner = Application.Current?.MainWindow
        };

        var result = await box.ShowDialogAsync();
        return result == Wpf.Ui.Controls.MessageBoxResult.Primary;
    }

    public async Task<SaveChoice> AskToSaveAsync(string title, string message)
    {
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = title,
            Content = message,
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Don't Save",
            CloseButtonText = "Stay",
            Owner = Application.Current?.MainWindow
        };

        return await box.ShowDialogAsync() switch
        {
            Wpf.Ui.Controls.MessageBoxResult.Primary => SaveChoice.Save,
            Wpf.Ui.Controls.MessageBoxResult.Secondary => SaveChoice.DontSave,
            _ => SaveChoice.Stay
        };
    }
}
