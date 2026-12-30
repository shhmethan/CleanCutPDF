using CleanCutPDF.App.Services;
using CleanCutPDF.Core;
using CleanCutPDF.Core.Diagnostics;
using CleanCutPDF.Core.Infrastructure;
using CleanCutPDF.Core.Licensing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CleanCutPDF.App.ViewModels;

/// <summary>
/// "Request a License" on the lock screen: the form, waiting for an answer, and using the key once
/// it arrives. The key goes through the same activation as one typed by hand.
/// </summary>
public sealed partial class LicenseRequestViewModel : ObservableObject
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    private readonly LicenseRequestClient _client;
    private readonly LicenseViewModel _license;
    private readonly IDialogService _dialogs;
    private readonly CrashLog _crashLog;
    private readonly AppLog _log;
    private bool _watching;

    public LicenseRequestViewModel(LicenseRequestClient client, LicenseViewModel license, IDialogService dialogs, CrashLog crashLog, AppLog log)
    {
        (_client, _license, _dialogs, _crashLog, _log) = (client, license, dialogs, crashLog, log);
        license.StateChanged += (_, _) => OnPropertyChanged(nameof(CanRequest));
        license.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LicenseViewModel.IsLocked) or nameof(LicenseViewModel.ShowKeyEntry))
            {
                OnPropertyChanged(nameof(CanRequest));
            }
        };
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRequest))]
    public partial bool IsFormOpen { get; private set; }

    /// <summary>A request was sent and has not been answered (or the key is not usable yet).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRequest))]
    public partial bool IsWaiting { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(CheckNowCommand), nameof(CancelRequestCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Name { get; set; } = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Email { get; set; } = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Company { get; set; } = "";

    [ObservableProperty]
    public partial string Note { get; set; } = "";

    [ObservableProperty]
    public partial string? Message { get; private set; }

    /// <summary>The button is only there when this build knows a server to ask.</summary>
    public bool CanRequest => _client.IsAvailable && _license.IsLocked && _license.ShowKeyEntry && !IsFormOpen && !IsWaiting;

    /// <summary>Picks up a request sent earlier. Call after the license was loaded.</summary>
    public async Task InitializeAsync()
    {
        if (!_client.IsAvailable || !_license.IsLocked)
        {
            return;
        }

        await _client.LoadAsync();
        if (_client.Details is { } details)
        {
            (Name, Email, Company, Note) = (details.Name, details.Email, details.Company, details.Note);
            IsWaiting = true;
            await CheckNowAsync();
        }
    }

    [RelayCommand]
    private void OpenForm()
    {
        Message = null;
        IsFormOpen = true;
    }

    [RelayCommand]
    private void CloseForm()
    {
        Message = null;
        IsFormOpen = false;
    }

    private bool CanSend() => !IsBusy && Name.Trim().Length > 0 && Email.Contains('@') && Company.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private Task SendAsync() => RunAsync("Sending your request…", async () =>
    {
        await SubmitAsync(new LicenseRequestDetails(Name.Trim(), Email.Trim(), Company.Trim(), Note.Trim()));
    });

    private async Task SubmitAsync(LicenseRequestDetails details)
    {
        LicenseRequestStatus status;
        try
        {
            status = await _client.SubmitAsync(details, AppInfo.Version);
        }
        catch (ServerException error) when (error.TryLater)
        {
            IsFormOpen = false;
            IsWaiting = true;
            Message = "The license server is not online right now. Your request is saved and is sent by itself as soon as the server is on. " +
                      "You can close CleanCutPDF; it tries again whenever it is open.";
            _ = WatchAsync();
            return;
        }
        catch (ServerException)
        {
            // Refused (a mistyped email, for example): back to the form, with nothing left to send.
            _client.Forget();
            IsWaiting = false;
            IsFormOpen = true;
            throw;
        }

        _log.Info("License", $"License request sent ({status.Id})");
        IsFormOpen = false;
        IsWaiting = true;
        await HandleAsync(status);
    }

    private bool IsIdle() => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task CheckNowAsync() => RunAsync("Checking your request…", async () =>
    {
        if (_client is { RequestId: null, Details: { } unsent })
        {
            await SubmitAsync(unsent); // Written while the server was off.
        }
        else
        {
            await HandleAsync(await _client.CheckAsync());
        }
    });

    /// <summary>Forgets the request on this computer, to send a different one.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task CancelRequestAsync()
    {
        if (await _dialogs.ConfirmAsync("New Request",
                "Send a new request instead? If the request you already sent is approved, this computer will not receive its key.", "New Request"))
        {
            _client.Forget();
            IsWaiting = false;
            OpenForm();
        }
    }

    private async Task HandleAsync(LicenseRequestStatus status)
    {
        var note = string.IsNullOrWhiteSpace(status.Message) ? "" : $"\n\n{status.Message}";
        switch (status.Status)
        {
            case LicenseRequestState.Pending:
                Message = $"Your request {status.Id} was sent and is waiting for approval. You can close CleanCutPDF; it checks again whenever it is open.";
                _ = WatchAsync();
                break;
            case LicenseRequestState.Approved when _client.OpenKey(status) is { } key:
                var result = await _license.ActivateKeyAsync(key);
                _log.Info("License", $"Request {status.Id} approved; activation: {result.Outcome}");
                if (result.Outcome == LicenseCheckOutcome.Verified)
                {
                    IsWaiting = false;
                    Message = null;
                    await FinishAsync();
                    await _dialogs.ShowMessageAsync("License Approved",
                        $"{result.Message}\n\nYour license key is:\n\n{key}\n\nKeep a copy in a safe place. It is not shown again, and you need it to activate CleanCutPDF on a new computer.{note}");
                }
                else if (result.Outcome is LicenseCheckOutcome.InvalidKey or LicenseCheckOutcome.NetworkError)
                {
                    // GitHub hands out the old list for a few minutes after a change.
                    Message = $"Your request was approved.{note}\n\nThe new license is being published, which can take about five minutes. CleanCutPDF keeps checking and unlocks by itself.";
                    _ = WatchAsync();
                }
                else
                {
                    Message = result.Message;
                }

                break;
            case LicenseRequestState.Approved:
                Stop($"Your request was approved, but the key was already delivered. Enter it above, or ask for a replacement and mention {status.Id}.{note}");
                break;
            case LicenseRequestState.Rejected:
                Stop($"Your request was not approved.{note}");
                break;
            default:
                Stop($"This license is no longer valid.{note}");
                break;
        }
    }

    private void Stop(string message)
    {
        _client.Forget();
        IsWaiting = false;
        Message = message;
    }

    private async Task FinishAsync()
    {
        try
        {
            await _client.FinishAsync();
        }
        catch (ServerException error)
        {
            _log.Info("License", $"The server was not told that the key arrived: {error.Message}"); // Harmless: only this computer could open its copy.
        }
    }

    /// <summary>Asks again every few minutes while the lock screen waits for an answer.</summary>
    private async Task WatchAsync()
    {
        if (_watching)
        {
            return;
        }

        _watching = true;
        try
        {
            while (true)
            {
                await Task.Delay(CheckInterval);
                if (!IsWaiting || !_license.IsLocked)
                {
                    return;
                }

                if (!IsBusy)
                {
                    await CheckNowAsync();
                }
            }
        }
        finally
        {
            _watching = false;
        }
    }

    private async Task RunAsync(string progress, Func<Task> work)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        Message = progress;
        try
        {
            await work();
        }
        catch (ServerException error) when (error.Code == "not_found" && IsWaiting)
        {
            Stop("The server no longer knows this request. Please send a new one.");
        }
        catch (ServerException error)
        {
            Message = error.Message;
            if (IsWaiting)
            {
                Message = $"Your request {_client.RequestId} was sent. The license server is not online right now, so there is no answer yet. " +
                          "CleanCutPDF keeps checking.";
                _ = WatchAsync();
            }
        }
        catch (Exception error)
        {
            _crashLog.Write("License request failed", error);
            Message = "Something went wrong with the request. Details were saved to crash.log.";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
