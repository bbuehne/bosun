using System.Windows;
using System.Windows.Controls;
using Bosun.Import;
using Bosun.UI.HostEditor;
using Microsoft.Extensions.Logging;

namespace Bosun.UI;

/// <summary>
/// The Import window (bs-coy8.3, ADR-019). Deliberately thin and untested, like the other windows: which
/// source is read from where, which rows can be picked, what runs after the pick and every sentence shown
/// are in <see cref="ImportHostsController"/> and <see cref="ImportTexts"/>, which are unit-tested. What
/// is left here is the part a test cannot cover and a bug cannot hide in: one action at a time, a busy
/// state, cancelling a read when the window closes, and never touching the window after it has closed.
/// </summary>
/// <remarks>
/// Every handler that is <c>async void</c> catches everything: an exception that escapes one goes to the
/// dispatcher's unhandled-exception handler. Closing is held only while a converted key is being
/// written, so the user is always told where that file went; a closing application is never held.
/// </remarks>
public partial class ImportWindow : Window
{
    private readonly ImportHostsController _controller;
    private readonly IImportFilePicker _filePicker;
    private readonly IKeyDestinationPicker _destinationPicker;
    private readonly ILogger? _logger;

    // Cancelled when the window closes: stops a read, and stops ssh. Not disposed: tasks may still hold its token.
    private readonly CancellationTokenSource _lifetime = new();

    private bool _busy;
    private bool _keyWriting;
    private bool _closed;
    private ImportSourceOption? _source;
    private string? _chosenFile;

    public ImportWindow(
        ImportHostsController controller,
        IImportFilePicker filePicker,
        IKeyDestinationPicker destinationPicker,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(filePicker);
        ArgumentNullException.ThrowIfNull(destinationPicker);

        InitializeComponent();

        _controller = controller;
        _filePicker = filePicker;
        _destinationPicker = destinationPicker;
        _logger = logger;

        Title = ImportTexts.WindowTitle;
        SourceComboBox.ItemsSource = controller.Sources;
        StatusTextBlock.Text = ImportTexts.ChooseSource;
    }

    /// <summary>What was imported. Set only when <see cref="Window.DialogResult"/> is true.</summary>
    public ImportOutcome? Outcome { get; private set; }

    // ---- choosing a source ----------------------------------------------------------------------------

    private async void OnSourceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (_busy || _closed || SourceComboBox.SelectedItem is not ImportSourceOption option)
            {
                return;
            }

            _source = option;
            _chosenFile = null;
            ShowEntries([], [], string.Empty);
            IntroTextBlock.Text = ImportTexts.SourceIntro(option.Source);
            SshNoteTextBlock.Text = ImportTexts.SshRunsOnlyForThePickedName;
            SshNoteTextBlock.Visibility = option.Source == ImportSource.OpenSshConfig ? Visibility.Visible : Visibility.Collapsed;
            ChooseFileButton.Visibility = option.CanChooseFile ? Visibility.Visible : Visibility.Collapsed;

            if (option.FileRequired)
            {
                // Bitvise keeps profiles wherever they were saved: there is no standard place to read.
                _chosenFile = _filePicker.PickFile(option.FileTitle!, option.FileFilter!);
                if (_chosenFile is null)
                {
                    SetStatus(ImportTexts.ChooseBitviseFirst);
                    return;
                }
            }

            await LoadAsync(option);
        }
        catch (Exception ex)
        {
            ReportUnexpected(ex, "choosing a source");
        }
    }

    private async void OnChooseFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_busy || _closed || _source is not { CanChooseFile: true } option)
            {
                return;
            }

            var file = _filePicker.PickFile(option.FileTitle!, option.FileFilter!);
            if (file is null)
            {
                return;
            }

            _chosenFile = file;
            await LoadAsync(option);
        }
        catch (Exception ex)
        {
            ReportUnexpected(ex, "choosing a file");
        }
    }

    private async Task LoadAsync(ImportSourceOption option)
    {
        SetBusy(true, ImportTexts.Reading);
        try
        {
            var listing = await _controller.LoadAsync(option.Source, _chosenFile, _lifetime.Token);
            if (_closed)
            {
                return;
            }

            ShowEntries(listing.Entries, listing.Notices, listing.Message);
        }
        catch (OperationCanceledException)
        {
            // The window was closed while it read.
        }
        finally
        {
            if (!_closed)
            {
                SetBusy(false, null);
            }
        }
    }

    // ---- importing the picked row ---------------------------------------------------------------------

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_busy || _closed || EntriesListView.SelectedItem is not ImportEntry entry)
            {
                return;
            }

            SetBusy(true, ImportTexts.Importing);
            try
            {
                var outcome = await _controller.ImportAsync(entry, new WindowPrompts(this), _lifetime.Token);
                if (_closed)
                {
                    if (outcome.KeyFileWritten is not null)
                    {
                        // Only an exit can close the window while a key is written (closing is held), and the
                        // exit does not wait for the user. The file is in the folder the user chose.
                        _logger?.LogWarning("Import: the application exited while a converted key was kept; the window could not say where");
                    }

                    return;
                }

                if (!outcome.Succeeded)
                {
                    SetStatus(outcome.Failure ?? ImportTexts.NotPickable);
                    return;
                }

                Outcome = outcome;
                DialogResult = true;
            }
            catch (OperationCanceledException)
            {
                // The window was closed, or the application is exiting, before anything was written.
            }
            finally
            {
                if (!_closed)
                {
                    SetBusy(false, null);
                }
            }
        }
        catch (Exception ex)
        {
            ReportUnexpected(ex, "importing");
        }
    }

    private void OnEntrySelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateImportButton();

    // ---- state ----------------------------------------------------------------------------------------

    private void ShowEntries(IReadOnlyList<ImportEntry> entries, IReadOnlyList<string> notices, string message)
    {
        EntriesListView.ItemsSource = entries;
        SetStatus(message.Length > 0 ? message : ImportTexts.ChooseSource);
        NoticesTextBlock.Text = string.Join(Environment.NewLine, notices);
        NoticesTextBlock.Visibility = notices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateImportButton();
    }

    // The status line is a live region (bs-4shq): a read that finishes or fails is spoken, not only drawn.
    private void SetStatus(string text)
    {
        StatusTextBlock.Text = text;
        ScreenReaderAnnouncements.TextChanged(StatusTextBlock);
    }

    private void SetBusy(bool busy, string? message)
    {
        _busy = busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SourceComboBox.IsEnabled = !busy;
        ChooseFileButton.IsEnabled = !busy;
        EntriesListView.IsEnabled = !busy;
        if (message is not null)
        {
            SetStatus(message);
        }

        UpdateImportButton();
    }

    private void UpdateImportButton() =>
        ImportButton.IsEnabled = !_busy && EntriesListView.SelectedItem is ImportEntry { IsSelectable: true };

    private void ReportUnexpected(Exception ex, string doing)
    {
        _logger?.LogError(ex, "Import: an unexpected error while {Doing}", doing);
        if (_closed)
        {
            return;
        }

        SetBusy(false, null);
        SetStatus("Something went wrong, and nothing was imported or saved. The log has the details.");
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);

        // A converted key is being written: closing now would lose the one chance to say where it went.
        // An exit is never held (WPF ignores a cancelled Closing then, and the exit must not wait on a dialog).
        if (_keyWriting && !ApplicationExit.Current.IsExiting)
        {
            e.Cancel = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _lifetime.Cancel();
        base.OnClosed(e);
    }

    /// <summary>The questions the flow asks, as message boxes and a save dialog on this window.</summary>
    private sealed class WindowPrompts(ImportWindow window) : IImportPrompts
    {
        public bool OfferKeyConversion(KeyConversionOffer offer) =>
            MessageBox.Show(
                window, offer.Message, ImportTexts.KeyOfferTitle, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            == MessageBoxResult.Yes;

        public string? PickKeyDestination(string? suggestedPath) => window._destinationPicker.PickDestination(suggestedPath);

        public void ShowProblem(string message) =>
            MessageBox.Show(window, message, "Choose another place", MessageBoxButton.OK, MessageBoxImage.Information);

        public void KeyWriteStarted() => window._keyWriting = true;

        public void KeyWriteFinished() => window._keyWriting = false;
    }
}
