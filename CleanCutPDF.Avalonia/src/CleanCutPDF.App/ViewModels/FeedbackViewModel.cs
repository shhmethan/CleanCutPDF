using System.Collections.ObjectModel;
using CleanCutPDF.App.Services;
using CleanCutPDF.Core;
using CleanCutPDF.Core.Diagnostics;
using CleanCutPDF.Core.Feedback;
using CleanCutPDF.Core.Infrastructure;
using CleanCutPDF.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CleanCutPDF.App.ViewModels;

public sealed record FeedbackKindOption(FeedbackKind Kind, string Label)
{
    public override string ToString() => Label;
}

/// <summary>The Feedback page: a message with screenshots or sample files, sent to the admin site instead of by email.</summary>
public sealed partial class FeedbackViewModel : ObservableObject
{
    /// <summary>How often the server is asked whether it is on, and only while something waits to be sent or a reply can come.</summary>
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(10);

    private readonly FeedbackClient _client;
    private readonly FeedbackOutbox _outbox;
    private readonly FeedbackReplies _replies;
    private readonly ActivityService _activity;
    private bool _retrying;
    private readonly IDialogService _dialogs;
    private readonly ISettingsService _settings;
    private readonly CrashLog _crashLog;
    private readonly AppLog _log;
    private string _clientId = Guid.NewGuid().ToString("N");

    public FeedbackViewModel(FeedbackClient client, FeedbackOutbox outbox, FeedbackReplies replies, ActivityService activity, IDialogService dialogs, ISettingsService settings, CrashLog crashLog, AppLog log)
    {
        (_outbox, _replies, _activity) = (outbox, replies, activity);
        (_client, _dialogs, _settings, _crashLog, _log) = (client, dialogs, settings, crashLog, log);
        SelectedKind = Kinds[0];
        Name = settings.Current.FeedbackName;
        settings.Changed += (_, current) =>
        {
            if (Name.Length == 0)
            {
                Name = current.FeedbackName;
            }
        };
        Files.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFiles));
        Waiting.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasWaiting));
        Replies.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasReplies));
    }

    public bool IsAvailable => _client.IsAvailable;

    public IReadOnlyList<FeedbackKindOption> Kinds { get; } =
    [
        new(FeedbackKind.Problem, "Something is not working"),
        new(FeedbackKind.Idea, "An idea or request"),
        new(FeedbackKind.Question, "A question"),
        new(FeedbackKind.Other, "Something else")
    ];

    public ObservableCollection<FeedbackFile> Files { get; } = [];

    public bool HasFiles => Files.Count > 0;

    /// <summary>Messages the server has not received yet.</summary>
    public ObservableCollection<WaitingFeedback> Waiting { get; } = [];

    public bool HasWaiting => Waiting.Count > 0;

    /// <summary>Answers to feedback sent from this computer, newest first.</summary>
    public ObservableCollection<FeedbackReply> Replies { get; } = [];

    public bool HasReplies => Replies.Count > 0;

    /// <summary>A reply came in that has not been on the screen yet; the main window says so.</summary>
    [ObservableProperty]
    public partial bool HasUnread { get; private set; }

    /// <summary>The Feedback page is the one being shown. Opening it marks the replies as read.</summary>
    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    partial void OnIsOpenChanged(bool value)
    {
        if (value && IsAvailable)
        {
            _ = CheckRepliesAsync();
        }
    }

    /// <summary>Sends what was written while the server was off and collects replies. Call once at startup.</summary>
    public async Task InitializeAsync()
    {
        if (IsAvailable)
        {
            await SendWaitingAsync();
            await CheckRepliesAsync();
            _ = RetryAsync();
        }
    }

    private async Task CheckRepliesAsync()
    {
        try
        {
            await _replies.LoadAsync();
            await ShowRepliesAsync(); // The saved ones right away: the server may be off or slow.
            if (await _replies.CheckAsync() is > 0 and var count)
            {
                _activity.Report(count == 1 ? "There is a reply to your feedback." : $"There are {count} replies to your feedback.");
                _log.Info("Feedback", $"Received {count} repl{(count == 1 ? "y" : "ies")}");
                await ShowRepliesAsync();
            }
        }
        catch (ServerException)
        {
            // Not online; asked again later.
        }
        catch (Exception error)
        {
            _crashLog.Write("Collecting feedback replies failed", error);
        }
    }

    private async Task ShowRepliesAsync()
    {
        if (IsOpen)
        {
            await _replies.MarkAllReadAsync();
        }

        var items = _replies.Items;
        HasUnread = items.Any(r => !r.IsRead);
        if (!items.Select(r => r.Id).SequenceEqual(Replies.Select(r => r.Id)))
        {
            Replies.Clear();
            items.ToList().ForEach(Replies.Add);
        }
    }

    [RelayCommand]
    private async Task DeleteReplyAsync(FeedbackReply reply)
    {
        if (await _dialogs.ConfirmAsync("Delete Reply", "Delete this reply from this computer?", "Delete"))
        {
            try
            {
                await _replies.RemoveAsync(reply);
                await ShowRepliesAsync();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Status = "The reply could not be deleted.";
            }
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task SendWaitingAsync()
    {
        IsBusy = true;
        try
        {
            var sent = await _outbox.SendAllAsync();
            if (sent > 0)
            {
                Status = sent == 1 ? "The server is online. Your saved message was sent." : $"The server is online. {sent} saved messages were sent.";
                _activity.Report(Status);
                _log.Info("Feedback", $"Sent {sent} saved message(s)");
            }
        }
        catch (Exception error)
        {
            _crashLog.Write("Sending saved feedback failed", error);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshWaitingAsync();
        _ = RetryAsync();
    }

    private async Task RefreshWaitingAsync()
    {
        var items = await _outbox.ListAsync();
        Waiting.Clear();
        foreach (var item in items)
        {
            Waiting.Add(item);
        }
    }

    private async Task RetryAsync()
    {
        if (_retrying)
        {
            return;
        }

        _retrying = true;
        try
        {
            while (_replies.CanHaveReplies || Waiting.Any(w => w.Problem is null))
            {
                await Task.Delay(RetryInterval);
                if (!IsBusy)
                {
                    await SendWaitingAsync();
                }

                await CheckRepliesAsync();
            }
        }
        finally
        {
            _retrying = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task EditWaitingAsync(WaitingFeedback item)
    {
        if (Message.Trim().Length > 0 || Files.Count > 0)
        {
            Status = "Send what is in the form first.";
            return;
        }

        try
        {
            var message = await _outbox.OpenAsync(item);
            (_clientId, Name, Message) = (message.ClientId, message.Name, message.Message);
            SelectedKind = Kinds.FirstOrDefault(k => k.Kind == message.Kind) ?? Kinds[0];
            message.Files.ToList().ForEach(Files.Add);
            _outbox.Remove(item);
            Waiting.Remove(item);
            Status = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status = "The saved message could not be opened.";
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task DeleteWaitingAsync(WaitingFeedback item)
    {
        if (await _dialogs.ConfirmAsync("Delete Message", "Delete this message without sending it?", "Delete"))
        {
            _outbox.Remove(item);
            Waiting.Remove(item);
        }
    }

    [ObservableProperty]
    public partial FeedbackKindOption SelectedKind { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    public partial string? Status { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(AddFilesCommand), nameof(PasteScreenshotCommand), nameof(RemoveFileCommand),
        nameof(SendWaitingCommand), nameof(EditWaitingCommand), nameof(DeleteWaitingCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsBusy { get; private set; }

    public bool IsIdle => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task AddFilesAsync() => await AddAsync(await _dialogs.PickFilesAsync("Attach Files", "Pictures, PDFs, and text files", FeedbackClient.FileTypes));

    /// <summary>Also used when files are dropped on the page.</summary>
    public async Task AddAsync(IReadOnlyList<string> paths)
    {
        if (IsBusy)
        {
            return;
        }

        Status = null;
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            try
            {
                if (FeedbackClient.Check(name, new FileInfo(path).Length, Files) is { } problem)
                {
                    Status = problem;
                    continue;
                }

                Files.Add(new FeedbackFile(name, await File.ReadAllBytesAsync(path)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Status = $"“{name}” could not be read.";
            }
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task PasteScreenshotAsync()
    {
        try
        {
            if (await _dialogs.ReadClipboardPictureAsync() is not { } png)
            {
                Status = "There is no picture on the clipboard. Press Windows+Shift+S to take one, then try again.";
                return;
            }

            var number = Enumerable.Range(1, FeedbackClient.MaxFiles + 1).First(n => Files.All(f => f.Name != $"Screenshot {n}.png"));
            var name = $"Screenshot {number}.png";
            Status = FeedbackClient.Check(name, png.Length, Files);
            if (Status is null)
            {
                Files.Add(new FeedbackFile(name, png));
            }
        }
        catch (Exception error)
        {
            _crashLog.Write("Reading a picture from the clipboard failed", error);
            Status = "The picture on the clipboard could not be read. Save it as a file and attach that instead.";
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void RemoveFile(FeedbackFile file) => Files.Remove(file);

    private bool CanSend() => !IsBusy && Message.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        IsBusy = true;
        Status = "Sending…";
        try
        {
            var name = Name.Trim();
            var message = new FeedbackMessage(_clientId, SelectedKind.Kind, name, "", Message.Trim(), Files.ToList());
            var saved = false;
            try
            {
                var id = await _client.SendAsync(message, AppInfo.Version);
                _log.Info("Feedback", $"Sent {id} with {Files.Count} attachment(s)");
            }
            catch (ServerException error) when (error.TryLater)
            {
                await _outbox.AddAsync(message, AppInfo.Version);
                await RefreshWaitingAsync();
                _log.Info("Feedback", "Saved until the server is online");
                saved = true;
            }

            if (_settings.Current.FeedbackName != name)
            {
                _settings.Update(s => s.FeedbackName = name);
            }

            _clientId = Guid.NewGuid().ToString("N");
            Message = "";
            Files.Clear();
            Status = saved
                ? "Thank you! The server is not online right now, so your message is saved. It is sent by itself once the server is on."
                : "Thank you! Your message was sent. If there is a reply, it appears on this page.";
            _ = RetryAsync();
        }
        catch (ServerException error)
        {
            Status = $"{error.Message} Nothing you typed was lost.";
        }
        catch (Exception error)
        {
            _crashLog.Write("Sending feedback failed", error);
            Status = "The message could not be sent. Details were saved to crash.log. Nothing you typed was lost.";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
