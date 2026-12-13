using System.Collections.ObjectModel;
using VideoTrimmerMaui.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using DataPackageOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation;

namespace VideoTrimmerMaui;

public partial class MainPage : ContentPage
{
    private readonly VideoProcessor processor = new();
    private readonly ObservableCollection<string> clips = new();
    private CancellationTokenSource? operation;
    private CancellationTokenSource? startPreviewRequest;
    private CancellationTokenSource? endPreviewRequest;
    private CancellationTokenSource? loadRequest;
    private bool syncing;
    private bool shuttingDown;
    private bool checkingForUpdates;
    private readonly MsiUpdateService updater = new();
    private MsiUpdate? availableUpdate;
    private string? downloadedInstaller;
    private int duration;
    private string video = "";

    public MainPage()
    {
        InitializeComponent();
        ExportProfile.ItemsSource = new[] { "Original", "GoPro 5.3K (16:9) - 5312x2988", "1080p (16:9) - 1920x1080", "Vertical (9:16) - 1080x1920", "Square (1:1) - 1080x1080", "720p (16:9) - 1280x720" };
        Reframe.ItemsSource = new[] { "Fit", "Fill", "Stretch" };
        TrimQuality.ItemsSource = new[] { "High (larger file)", "Balanced", "Small (smaller file)" };
        MergeResolution.ItemsSource = new[] { "720p (1280x720)", "1080p (1920x1080)", "1440p (2560x1440)", "GoPro 5.3K (5312x2988)" };
        MergeFps.ItemsSource = new[] { "24 fps", "30 fps", "60 fps" };
        MergeQuality.ItemsSource = new[] { "High Quality", "Balanced", "Smaller File" };
        MergeEncoder.ItemsSource = new[] { "Auto (GPU with CPU fallback)", "GPU H.264 Fast (NVENC)", "CPU H.264 Quality", "GPU HEVC 5.3K (NVENC)", "CPU HEVC 5.3K Quality" };
        ExportProfile.SelectedIndex = Reframe.SelectedIndex = MergeQuality.SelectedIndex = MergeEncoder.SelectedIndex = 0;
        TrimQuality.SelectedIndex = MergeResolution.SelectedIndex = MergeFps.SelectedIndex = 1;
        ClipList.ItemsSource = clips;
        AttachFileDrop(TrimDrop, false);
        AttachFileDrop(CombineDrop, true);
        AttachFileDrop(ClipList, true);
        DarkMode.IsToggled = Application.Current!.UserAppTheme == AppTheme.Dark;
        DarkMode.Toggled += (_, e) =>
        {
            Preferences.Default.Set("DarkMode", e.Value);
            Application.Current!.UserAppTheme = e.Value ? AppTheme.Dark : AppTheme.Light;
            ApplyTheme();
        };
        SizeChanged += (_, _) => UpdateLayout();
        TrimWorkspace.SizeChanged += (_, _) => UpdateLayout();
        CombineWorkspace.SizeChanged += (_, _) => UpdateLayout();
        Loaded += async (_, _) =>
        {
            ApplyTheme();
            UpdateLayout();
            await CheckForUpdatesAsync(userInitiated: false);
        };
    }

    private void ApplyTheme()
    {
        if (Window?.Handler?.PlatformView is Microsoft.UI.Xaml.Window native &&
            native.Content is Microsoft.UI.Xaml.FrameworkElement root)
            root.RequestedTheme = DarkMode.IsToggled
                ? Microsoft.UI.Xaml.ElementTheme.Dark : Microsoft.UI.Xaml.ElementTheme.Light;
        SelectTab(CombineWorkspace.IsVisible);
    }

    private void UpdateLayout()
    {
        bool narrow = Width < 960;
        Grid.SetRow(Tools, narrow ? 1 : 0);
        Grid.SetColumn(Tools, narrow ? 0 : 1);
        Toolbar.RowSpacing = narrow ? 10 : 0;
        Grid.SetColumn(AudioOptions, narrow ? 0 : 1);
        Grid.SetRow(AudioOptions, narrow ? 1 : 0);

        // Give star rows a finite viewport while retaining scrolling at small sizes.
        TrimContent.HeightRequest = Math.Max(430, TrimWorkspace.Height);
        CombineContent.HeightRequest = Math.Max(narrow ? 490 : 450, CombineWorkspace.Height);
    }

    private void TrimTabClicked(object sender, EventArgs e) => SelectTab(false);
    private void CombineTabClicked(object sender, EventArgs e) => SelectTab(true);
    private void SelectTab(bool combine)
    {
        TrimWorkspace.IsVisible = !combine;
        CombineWorkspace.IsVisible = combine;
        var inactive = Color.FromArgb(DarkMode.IsToggled ? "#334155" : "#DCE5F0");
        var text = Color.FromArgb(DarkMode.IsToggled ? "#F1F5F9" : "#162339");
        var active = Color.FromArgb("#2563EB");
        TrimTab.BackgroundColor = combine ? inactive : active;
        CombineTab.BackgroundColor = combine ? active : inactive;
        TrimTab.TextColor = combine ? text : Colors.White;
        CombineTab.TextColor = combine ? Colors.White : text;
    }

    private nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle((Microsoft.UI.Xaml.Window)Window.Handler!.PlatformView!);
    private async Task<string[]> PickFilesAsync(bool multiple, bool music = false)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Desktop, ViewMode = PickerViewMode.List };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        foreach (string extension in music ? new[] { ".mp3", ".wav", ".m4a", "*" } : new[] { ".mp4", ".mov", ".mkv", ".avi", ".wmv", ".m4v", ".ts", ".mts", ".m2ts", "*" })
            picker.FileTypeFilter.Add(extension);
        if (multiple)
            return (await picker.PickMultipleFilesAsync()).Select(file => file.Path).ToArray();
        var file = await picker.PickSingleFileAsync();
        return file is null ? [] : [file.Path];
    }

    private async void ChooseVideoClicked(object sender, EventArgs e)
    {
        try
        {
            var files = await PickFilesAsync(false);
            if (files.Length > 0) await LoadVideoAsync(files[0]);
        }
        catch (Exception ex) { await ShowErrorAsync(ex); }
    }

    private async void AddVideosClicked(object sender, EventArgs e)
    {
        try { await AddClipsAsync(await PickFilesAsync(true)); }
        catch (Exception ex) { await ShowErrorAsync(ex); }
    }

    private async void ChooseMusicClicked(object sender, EventArgs e)
    {
        try
        {
            var files = await PickFilesAsync(false, true);
            if (files.Length > 0) MusicPath.Text = files[0];
        }
        catch (Exception ex) { await ShowErrorAsync(ex); }
    }

    private async void ChooseFolderClicked(object sender, EventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Desktop };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) OutputFolder.Text = folder.Path;
        }
        catch (Exception ex) { await ShowErrorAsync(ex); }
    }

    private void AttachFileDrop(VisualElement view, bool combine)
    {
        view.HandlerChanged += (_, _) =>
        {
            if (view.Handler?.PlatformView is not Microsoft.UI.Xaml.FrameworkElement native) return;
            native.AllowDrop = true;
            native.DragOver += (_, args) =>
            {
                args.AcceptedOperation = operation is null && args.DataView.Contains(StandardDataFormats.StorageItems)
                    ? DataPackageOperation.Copy : DataPackageOperation.None;
                args.Handled = true;
            };
            native.Drop += async (_, args) =>
            {
                args.Handled = true;
                if (operation is not null || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
                var deferral = args.GetDeferral();
                try
                {
                    var items = await args.DataView.GetStorageItemsAsync();
                    if (combine) await AddClipsAsync(items.Select(item => item.Path));
                    else if (items.FirstOrDefault() is { } item) await LoadVideoAsync(item.Path);
                }
                catch (Exception ex) { await ShowErrorAsync(ex); }
                finally { deferral.Complete(); }
            };
        };
    }

    private async Task AddClipsAsync(IEnumerable<string> paths)
    {
        var files = paths.SelectMany(path => Directory.Exists(path) ? Directory.GetFiles(path) : new[] { path })
            .Where(File.Exists).OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(path => path, StringComparer.CurrentCultureIgnoreCase).ToArray();
        string extension = clips.Count > 0 ? Path.GetExtension(clips[0]) : files.Length > 0 ? Path.GetExtension(files[0]) : "";
        if (files.Any(path => !string.Equals(extension, Path.GetExtension(path), StringComparison.OrdinalIgnoreCase)))
        {
            await DisplayAlertAsync("Error", "Files are not the same extension, unable to merge.", "OK");
            return;
        }
        foreach (string path in files)
            if (!clips.Contains(path, StringComparer.OrdinalIgnoreCase)) clips.Add(path);
    }

    private async Task LoadVideoAsync(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Video file not found.", path);
        loadRequest?.Cancel();
        startPreviewRequest?.Cancel();
        endPreviewRequest?.Cancel();
        var request = new CancellationTokenSource();
        loadRequest = request;
        video = path;
        VideoPath.Text = path;
        StartPreview.Source = EndPreview.Source = null;
        StartPlaceholder.IsVisible = EndPlaceholder.IsVisible = true;
        StartPlaceholder.Text = EndPlaceholder.Text = "Loading preview...";
        DurationLabel.Text = "Duration: loading...";
        try
        {
            duration = Math.Max(0, await processor.GetDurationAsync(path, request.Token));
            if (request.IsCancellationRequested) return;
            syncing = true;
            StartSlider.Value = EndSlider.Value = 0;
            StartSlider.Maximum = EndSlider.Maximum = Math.Max(1, duration);
            EndSlider.Value = Math.Max(0, duration - 1);
            syncing = false;
            DurationLabel.Text = duration > 0 ? $"Duration: {FormatTime(duration)}" : "Duration: unavailable";
            SyncFields();
            QueuePreview(true);
            QueuePreview(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (loadRequest == request) loadRequest = null;
            request.Dispose();
        }
    }

    private void StartSliderChanged(object sender, ValueChangedEventArgs e) => ChangePosition(true, e.NewValue);
    private void EndSliderChanged(object sender, ValueChangedEventArgs e) => ChangePosition(false, e.NewValue);
    private void ChangePosition(bool start, double value)
    {
        if (syncing || StartSlider is null || EndSlider is null) return;
        syncing = true;
        if (start)
        {
            StartSlider.Value = Math.Round(value);
            if (StartSlider.Value > EndSlider.Value) EndSlider.Value = StartSlider.Value;
        }
        else
        {
            EndSlider.Value = Math.Round(value);
            if (EndSlider.Value < StartSlider.Value) StartSlider.Value = EndSlider.Value;
        }
        syncing = false;
        SyncFields();
        QueuePreview(true);
        QueuePreview(false);
    }

    private static string FormatTime(int seconds) => $"{seconds / 3600:D2}:{seconds / 60 % 60:D2}:{seconds % 60:D2}";
    private void SyncFields()
    {
        SetFields((int)StartSlider.Value, FromHH, FromMM, FromSS);
        SetFields((int)EndSlider.Value, ToHH, ToMM, ToSS);
        StartTimeLabel.Text = FormatTime((int)StartSlider.Value);
        EndTimeLabel.Text = FormatTime((int)EndSlider.Value);
    }

    private static void SetFields(int seconds, Entry hours, Entry minutes, Entry secs)
    {
        hours.Text = (seconds / 3600).ToString("D2");
        minutes.Text = (seconds / 60 % 60).ToString("D2");
        secs.Text = (seconds % 60).ToString("D2");
    }

    private void TimeCommitted(object sender, FocusEventArgs e) => CommitTime((Entry)sender);
    private void TimeCompleted(object sender, EventArgs e) => CommitTime((Entry)sender);
    private void CommitTime(Entry entry)
    {
        if (syncing) return;
        bool start = entry == FromHH || entry == FromMM || entry == FromSS;
        int Parse(Entry field, bool hours = false) => Math.Clamp(int.TryParse(field.Text, out int value) ? value : 0, 0, hours ? 99 : 59);
        int seconds = start ? Parse(FromHH, true) * 3600 + Parse(FromMM) * 60 + Parse(FromSS) : Parse(ToHH, true) * 3600 + Parse(ToMM) * 60 + Parse(ToSS);
        ChangePosition(start, Math.Min(seconds, start ? StartSlider.Maximum : EndSlider.Maximum));
    }

    private async void QueuePreview(bool start)
    {
        if (string.IsNullOrEmpty(video) || shuttingDown) return;
        if (start) startPreviewRequest?.Cancel(); else endPreviewRequest?.Cancel();
        var request = new CancellationTokenSource();
        if (start) startPreviewRequest = request; else endPreviewRequest = request;
        string path = video;
        int seconds = (int)(start ? StartSlider.Value : EndSlider.Value);
        // Seeking at the duration itself cannot produce a frame.
        seconds = Math.Min(seconds, Math.Max(0, duration - 1));
        try
        {
            await Task.Delay(175, request.Token);
            byte[] bytes = await processor.GetPreviewAsync(path, seconds, request.Token);
            if (request.IsCancellationRequested || shuttingDown) return;
            (start ? StartPreview : EndPreview).Source = ImageSource.FromStream(() => new MemoryStream(bytes));
            (start ? StartPlaceholder : EndPlaceholder).IsVisible = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested && !shuttingDown)
            {
                (start ? StartPlaceholder : EndPlaceholder).Text = "Preview unavailable";
                (start ? StartPlaceholder : EndPlaceholder).IsVisible = true;
            }
        }
        finally
        {
            if (start && startPreviewRequest == request) startPreviewRequest = null;
            if (!start && endPreviewRequest == request) endPreviewRequest = null;
            request.Dispose();
        }
    }

    private async void TrimClicked(object sender, EventArgs e)
    {
        CommitTime(FromSS);
        CommitTime(ToSS);
        var options = new TrimOptions(video, OutputFolder.Text?.Trim() ?? "", (int)StartSlider.Value, (int)EndSlider.Value,
            (string)ExportProfile.SelectedItem, (string)Reframe.SelectedItem, (string)TrimQuality.SelectedItem);
        await RunOperationAsync(false, (progress, token) => processor.TrimAsync(options, progress, token));
    }

    private async void MergeClicked(object sender, EventArgs e)
    {
        var options = new MergeOptions(clips.ToArray(), string.IsNullOrWhiteSpace(OutputFolder.Text) ? @"C:\temp" : OutputFolder.Text.Trim(),
            (string)MergeResolution.SelectedItem, (string)MergeFps.SelectedItem, (string)MergeQuality.SelectedItem,
            (string)MergeEncoder.SelectedItem, MusicPath.Text ?? "", (int)Math.Round(MusicVolume.Value), ReplaceAudio.IsChecked);
        await RunOperationAsync(true, (progress, token) => processor.MergeAsync(options, progress, token));
    }

    private async Task RunOperationAsync(bool merge, Func<IProgress<ProcessingProgress>, CancellationToken, Task<string>> run)
    {
        if (operation is not null || shuttingDown) return;
        using var request = new CancellationTokenSource();
        operation = request;
        SetBusy(true);
        Label status = merge ? MergeStatus : TrimStatus;
        status.Text = merge ? "Preparing merge..." : "Processing video...";
        OperationProgress.Progress = 0;
        var progress = new Progress<ProcessingProgress>(update =>
        {
            if (operation != request || shuttingDown) return;
            status.Text = update.Message;
            OperationProgress.IsVisible = update.Fraction.HasValue;
            BusyIndicator.IsVisible = !update.Fraction.HasValue;
            OperationProgress.Progress = Math.Clamp(update.Fraction ?? 0, 0, 1);
        });
        try
        {
            string output = await run(progress, request.Token);
            status.Text = $"Done: {output}";
            if (merge && !shuttingDown)
            {
                await DisplayAlertAsync("Merge Complete", $"Videos merged successfully.\n\nOutput:\n{output}", "OK");
                if (OpenOutput.IsChecked)
                {
                    try
                    {
                        if (!await Launcher.Default.OpenAsync(new OpenFileRequest("Merged video", new ReadOnlyFile(output))))
                            await DisplayAlertAsync("Open Output Failed", $"Merge succeeded, but no application opened the output.\n{output}", "OK");
                    }
                    catch (Exception ex)
                    {
                        await DisplayAlertAsync("Open Output Failed", $"Merge succeeded, but could not open the output file: {ex.Message}", "OK");
                    }
                }
            }
        }
        catch (OperationCanceledException) { status.Text = "Cancelled."; }
        catch (Exception ex)
        {
            status.Text = merge ? "Merge failed." : "Trim failed.";
            await ShowErrorAsync(ex);
        }
        finally
        {
            operation = null;
            if (!shuttingDown) SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        TrimHeader.IsEnabled = TrimSettings.IsEnabled = CombineHeader.IsEnabled = !busy;
        MergeOptionsPanel.IsEnabled = ClipList.IsEnabled = ClipActions.IsEnabled = MusicPanel.IsEnabled = !busy;
        OperationPanel.IsVisible = busy;
        BusyIndicator.IsVisible = busy;
        OperationProgress.IsVisible = false;
    }

    private void CancelClicked(object sender, EventArgs e) => operation?.Cancel();
    private void ClearClipsClicked(object sender, EventArgs e) => clips.Clear();
    private void ClearMusicClicked(object sender, EventArgs e) => MusicPath.Text = "";
    private void MusicVolumeChanged(object sender, ValueChangedEventArgs e)
    {
        if (MusicVolumeLabel is not null) MusicVolumeLabel.Text = $"{Math.Round(e.NewValue)}%";
    }
    private void MoveUpClicked(object sender, EventArgs e) => MoveClip(-1);
    private void MoveDownClicked(object sender, EventArgs e) => MoveClip(1);
    private void MoveClip(int direction)
    {
        if (ClipList.SelectedItem is not string selected) return;
        int index = clips.IndexOf(selected);
        if (index + direction < 0 || index + direction >= clips.Count) return;
        clips.Move(index, index + direction);
        ClipList.SelectedItem = selected;
    }
    private void RemoveClipClicked(object sender, EventArgs e)
    {
        if (ClipList.SelectedItem is string selected) clips.Remove(selected);
    }

    private async void RestartClicked(object sender, EventArgs e)
    {
        if (operation is not null && !await DisplayAlertAsync("Restart app", "Cancel the current operation and restart?", "Restart", "Keep working")) return;
        var window = Window;
        var page = new MainPage();
        Shutdown();
        window.Page = page;
    }

    private async void CheckForUpdatesClicked(object sender, EventArgs e)
    {
        await CheckForUpdatesAsync(userInitiated: true);
    }

    private async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (checkingForUpdates || operation is not null || shuttingDown) return;

        checkingForUpdates = true;
        try
        {
            if (!updater.IsEnabled || !updater.IsInstalled)
            {
                if (userInitiated)
                    await DisplayAlertAsync("Updates", updater.IsEnabled
                        ? "Automatic updates work from the per-user MSI installation, not from development builds or older Velopack/ClickOnce installs."
                        : "Updates are disabled in this build's publish settings.", "OK");
                return;
            }
            long lastCheck = Preferences.Default.Get("LastMsiUpdateCheckUtc", 0L);
            if (!userInitiated && DateTime.UtcNow.Ticks - lastCheck < TimeSpan.TicksPerDay) return;
            Preferences.Default.Set("LastMsiUpdateCheckUtc", DateTime.UtcNow.Ticks);
            var update = availableUpdate ?? await updater.CheckAsync();
            if (shuttingDown) return;
            if (update is null)
            {
                if (userInitiated)
                    await DisplayAlertAsync("Video Trimmer", "You are up to date.", "OK");
                return;
            }

            availableUpdate = update;
            UpdateButton.Text = "Update available";
            UpdateButton.BackgroundColor = Color.FromArgb("#2563EB");
            UpdateButton.TextColor = Colors.White;
            if (!userInitiated) return;

            bool download = await DisplayAlertAsync(
                "Update Available",
                $"Version {update.Version} is available.\n\n{update.ReleaseNotes}\n\n" +
                (updater.RequiresSignature ? "The installer must match the configured trusted publisher." : "Publisher-signature enforcement is disabled for this build. Only continue if you trust this release source.") +
                "\n\nDownload the update?",
                "Download",
                "Later");
            if (!download || shuttingDown) return;
            if (operation is not null)
            {
                await DisplayAlertAsync("Updates", "Wait for the current video operation to finish before updating.", "OK");
                return;
            }

            using var request = new CancellationTokenSource();
            operation = request;
            SetBusy(true);
            UpdateButton.IsEnabled = false;
            try
            {
                if (downloadedInstaller is null || !File.Exists(downloadedInstaller))
                {
                    var progress = new Progress<double>(fraction =>
                    {
                        if (shuttingDown || operation != request) return;
                        UpdateButton.Text = $"Downloading {fraction:P0}";
                        BusyIndicator.IsVisible = false;
                        OperationProgress.IsVisible = true;
                        OperationProgress.Progress = fraction;
                    });
                    downloadedInstaller = await updater.DownloadAsync(update, progress, request.Token);
                }
                if (shuttingDown) return;
                UpdateButton.Text = "Update ready";
                bool restart = await DisplayAlertAsync(
                    "Update Ready",
                    "The download checksum and MSI identity were verified. Close Video Trimmer, install the update, and reopen it?",
                    "Install and restart",
                    "Later");
                if (restart && !shuttingDown)
                {
                    await updater.VerifyInstallerAsync(downloadedInstaller, update, request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    if (shuttingDown) return;
                    updater.StartInstall(downloadedInstaller, update);
                    Shutdown();
                    Application.Current!.Quit();
                }
            }
            finally
            {
                operation = null;
                if (!shuttingDown)
                {
                    SetBusy(false);
                    UpdateButton.IsEnabled = true;
                    UpdateButton.Text = downloadedInstaller is null ? "Update available" : "Update ready";
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (userInitiated)
                await DisplayAlertAsync("Update Check Failed", ex.Message, "OK");
        }
        finally
        {
            checkingForUpdates = false;
        }
    }

    private Task ShowErrorAsync(Exception ex) => shuttingDown ? Task.CompletedTask : DisplayAlertAsync("Error", ex.Message, "OK");
    public void Shutdown()
    {
        shuttingDown = true;
        operation?.Cancel();
        loadRequest?.Cancel();
        startPreviewRequest?.Cancel();
        endPreviewRequest?.Cancel();
        processor.Dispose();
    }
}
