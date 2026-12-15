namespace PrintavoShipper.App.Services;

public enum SaveChoice
{
    Save,
    DontSave,
    Stay
}

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message);

    Task<SaveChoice> AskToSaveAsync(string title, string message);
}
