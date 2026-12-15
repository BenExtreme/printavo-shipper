using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace PrintavoShipper.App.Services;

/// <summary>
/// Resolves the requested ViewModel from the DI container (each nav target
/// is registered Scoped/Transient in App.xaml.cs) and swaps it into the
/// shell's ContentControl, which selects the matching View via a
/// DataTemplate keyed on the ViewModel's type (see App.xaml).
/// </summary>
public class NavigationService : INavigationService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly Stack<object> _backStack = new();
    private bool _isLeaving;

    public NavigationService(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public object? CurrentViewModel { get; private set; }

    public bool CanGoBack => _backStack.Count > 0;

    public event Action? CurrentViewModelChanged;

    public void NavigateTo<TViewModel>() where TViewModel : ObservableObject => NavigateTo<TViewModel>(_ => { });

    public void NavigateTo<TViewModel>(Action<TViewModel> initialize) where TViewModel : ObservableObject
    {
        var viewModel = _serviceProvider.GetRequiredService<TViewModel>();

        // Reference-equal re-navigation (e.g. re-clicking the already-active
        // pane item, which resolves the same Scoped-as-singleton instance)
        // stays put — pushing it would create a redundant back-stack entry
        // that just re-lands on the same screen.
        if (ReferenceEquals(CurrentViewModel, viewModel))
        {
            initialize(viewModel);
            return;
        }

        Leave(() =>
        {
            initialize(viewModel);
            if (CurrentViewModel is not null)
            {
                _backStack.Push(CurrentViewModel);
            }

            CurrentViewModel = viewModel;
            CurrentViewModelChanged?.Invoke();
        });
    }

    public void GoBack() => Leave(() =>
    {
        if (_backStack.Count == 0)
        {
            return;
        }

        CurrentViewModel = _backStack.Pop();
        CurrentViewModelChanged?.Invoke();
    });

    public async Task<bool> ConfirmLeaveAsync()
    {
        if (CurrentViewModel is not IUnsavedChanges { HasUnsavedChanges: true } screen)
        {
            return true;
        }

        // Saving takes a moment, with the window still clickable — don't ask twice.
        if (_isLeaving)
        {
            return false;
        }

        _isLeaving = true;
        try
        {
            return await screen.TryLeaveAsync();
        }
        finally
        {
            _isLeaving = false;
        }
    }

    // Runs synchronously unless there's something to ask about: the await
    // completes immediately when nothing is unsaved.
    private async void Leave(Action navigate)
    {
        if (await ConfirmLeaveAsync())
        {
            navigate();
        }
    }
}
