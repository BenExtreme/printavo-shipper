using CommunityToolkit.Mvvm.ComponentModel;

namespace PrintavoShipper.App.Services;

public interface INavigationService
{
    object? CurrentViewModel { get; }

    bool CanGoBack { get; }

    event Action? CurrentViewModelChanged;

    void NavigateTo<TViewModel>() where TViewModel : ObservableObject;

    void NavigateTo<TViewModel>(Action<TViewModel> initialize) where TViewModel : ObservableObject;

    void GoBack();

    /// <summary>True if the current screen can be left: nothing unsaved, or the person saved or discarded it. NavigateTo and GoBack check this themselves; closing the app has to ask.</summary>
    Task<bool> ConfirmLeaveAsync();
}
