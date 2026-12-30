using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace CleanCutPDF.App.Views;

/// <summary>Open Output Folder plus the folder shortcuts (its data context is the one shared FolderShortcutsViewModel).</summary>
public partial class FolderShortcutBar : UserControl
{
    /// <summary>What Open Output Folder does on this page (Rename Only has its own output folder).</summary>
    public static readonly StyledProperty<ICommand?> OpenOutputCommandProperty =
        AvaloniaProperty.Register<FolderShortcutBar, ICommand?>(nameof(OpenOutputCommand));

    public FolderShortcutBar() => InitializeComponent();

    public ICommand? OpenOutputCommand
    {
        get => GetValue(OpenOutputCommandProperty);
        set => SetValue(OpenOutputCommandProperty, value);
    }
}
