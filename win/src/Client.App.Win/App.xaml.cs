using System.IO;

namespace Client.App.Win;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\LokiClient.SingleInstance";
    private const string ActivationEventName = @"Local\LokiClient.Activate";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activationEvent;
    private CancellationTokenSource? _activationListenerCancellation;
    private bool _ownsSingleInstanceMutex;

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            Shutdown();
            return;
        }

        _ownsSingleInstanceMutex = true;
        _activationEvent = new EventWaitHandle(
            initialState: false,
            mode: EventResetMode.AutoReset,
            name: ActivationEventName);
        _activationListenerCancellation = new CancellationTokenSource();
        StartActivationListener(_activationListenerCancellation.Token);

        base.OnStartup(e);
        try
        {
            Client.Storage.ClientStateReset.ApplyIfNeeded(Client.Core.AppPaths.CreateDefault());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            System.Windows.MessageBox.Show(
                "Не удалось безопасно подготовить данные клиента после обновления. " +
                "Перезапустите приложение или обратитесь в поддержку.\n\n" + ex.Message,
                "Cake Proxy VPN",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        FontBootstrapper.EnsureInstalled();
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            try
            {
                Client.Updater.UpdateCandidateHealth.MarkHealthyIfCandidate(
                    e.Args,
                    Client.Updater.UpdateService.GetCurrentApplicationVersion(),
                    Client.Core.AppPaths.CreateDefault().DataDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // The detached supervisor interprets a missing marker as a bad
                // candidate and restores the previous application binaries.
                System.Diagnostics.Debug.WriteLine(ex);
            }
        });
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _activationListenerCancellation?.Cancel();
        _activationEvent?.Set();
        _activationEvent?.Dispose();
        _activationListenerCancellation?.Dispose();
        if (_ownsSingleInstanceMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
        }

        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void StartActivationListener(CancellationToken cancellationToken)
    {
        var activationEvent = _activationEvent;
        if (activationEvent is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            var waitHandles = new WaitHandle[] { activationEvent, cancellationToken.WaitHandle };
            while (!cancellationToken.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(waitHandles) != 0 || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow is MainWindow window)
                    {
                        window.ActivateFromExternalLaunch();
                    }
                });
            }
        }, CancellationToken.None);
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var activationEvent = EventWaitHandle.OpenExisting(ActivationEventName);
            activationEvent.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
        }
    }
}
