using System.IO;
using Microsoft.Win32;

namespace Bosun.UI.HostEditor;

/// <summary>Real <see cref="IImportFilePicker"/>, wrapping <see cref="OpenFileDialog"/>. Never exercised
/// by the default test suite: a real file dialog is exactly the kind of live Win32 UI CLAUDE.md's
/// worktree-safety rules keep out of automated runs.</summary>
public sealed class Win32ImportFilePicker : IImportFilePicker
{
    public string? PickFile(string title, string filter)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            CheckFileExists = true,
            CheckPathExists = true,
            Multiselect = false,
            Filter = filter,
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}

/// <summary>Real <see cref="IKeyDestinationPicker"/>, wrapping <see cref="SaveFileDialog"/>. Not
/// exercised by the default suite.</summary>
public sealed class Win32KeyDestinationPicker : IKeyDestinationPicker
{
    public string? PickDestination(string? suggestedPath)
    {
        var dialog = new SaveFileDialog
        {
            Title = ImportTexts.KeySaveDialogTitle,
            // The suggested folder may not exist yet (a folder under the profile that is made only once the
            // user agrees), so the dialog must be allowed to name one. The controller checks the result.
            CheckPathExists = false,
            OverwritePrompt = false,
            AddExtension = false,
            Filter = "All files (*.*)|*.*",
        };

        if (!string.IsNullOrWhiteSpace(suggestedPath))
        {
            var folder = Path.GetDirectoryName(suggestedPath);
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            {
                dialog.InitialDirectory = folder;
                dialog.FileName = Path.GetFileName(suggestedPath);
            }
            else
            {
                // A folder that does not exist yet cannot be opened; the full path in the name box still
                // shows the user where Bosun suggests, and accepting it creates the folder.
                dialog.FileName = suggestedPath;
            }
        }

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
