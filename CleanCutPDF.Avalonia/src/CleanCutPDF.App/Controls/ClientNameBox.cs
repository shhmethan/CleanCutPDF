using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace CleanCutPDF.App.Controls;

/// <summary>
/// The client-name box with suggestions, shared by Split &amp; Rename and Rename Only.
/// Bind <c>Text</c> and <c>AsyncPopulator</c> only: the box fills its own list. Never bind
/// ItemsSource to a list that changing the name replaces, because that re-enters the box
/// while it is committing a pick ("Index was out of range", and a name the form never got).
/// </summary>
public sealed class ClientNameBox : AutoCompleteBox
{
    private TextBox? _textBox;
    private bool _clickedList;

    public ClientNameBox()
    {
        FilterMode = AutoCompleteFilterMode.None; // The suggestions arrive filtered and ranked.
        MinimumPrefixLength = 1;
        MinimumPopulateDelay = TimeSpan.Zero;
    }

    protected override Type StyleKeyOverride => typeof(AutoCompleteBox);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _textBox = e.NameScope.Find<TextBox>("PART_TextBox");
        e.NameScope.Find<Control>("PART_SelectingItemsControl")?.AddHandler(PointerPressedEvent,
            (_, _) => _clickedList = true, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnDropDownOpened(EventArgs e)
    {
        _clickedList = false;
        base.OnDropDownOpened(e);
    }

    /// <summary>
    /// Clicking a suggestion moves the keyboard focus onto its row. Once the list closes that row is
    /// gone and typing went nowhere, so the cursor returns to the end of the picked name.
    /// </summary>
    protected override void OnDropDownClosed(EventArgs e)
    {
        base.OnDropDownClosed(e);
        if (_clickedList)
        {
            _clickedList = false;
            Dispatcher.UIThread.Post(FocusEndOfText, DispatcherPriority.Input); // After the row has taken the focus.
        }
    }

    private void FocusEndOfText()
    {
        if (_textBox is null || !IsEffectivelyVisible)
        {
            return;
        }

        _textBox.Focus();
        var end = _textBox.Text?.Length ?? 0;
        _textBox.CaretIndex = end;
        _textBox.SelectionStart = end;
        _textBox.SelectionEnd = end;
    }
}
