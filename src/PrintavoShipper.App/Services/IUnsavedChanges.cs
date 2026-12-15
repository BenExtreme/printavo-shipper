namespace PrintavoShipper.App.Services;

/// <summary>A screen that has to be saved. INavigationService asks it before leaving, so edits are never dropped or left behind unnoticed.</summary>
public interface IUnsavedChanges
{
    bool HasUnsavedChanges { get; }

    /// <summary>Asks whether to save; false to stay on the screen (the person's choice, or the save failed).</summary>
    Task<bool> TryLeaveAsync();
}
