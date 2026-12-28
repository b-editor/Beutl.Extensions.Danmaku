using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Extensions.Danmaku.Comments;
using Beutl.Extensions.Danmaku.Properties;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using static Beutl.Extensions.Danmaku.Editing.BeutlUi;

namespace Beutl.Extensions.Danmaku.Editing;

/// <summary>
/// The view of the Danmaku tool tab, laid out like Beutl's own tool tabs. It has two pages: the editor
/// (the comment list and the selected comment) and the import page, which takes the whole tab like a browser's
/// download page. Its DataContext is a <see cref="DanmakuTabViewModel"/>.
/// </summary>
public sealed class DanmakuTabView : UserControl
{
    private const double TimeWidth = 84;
    private const double PositionWidth = 76;
    private const double SizeWidth = 64;
    private const double ColorWidth = 44;
    private const double DetailWidth = 380;
    private const double WideLayoutMinWidth = 820;

    // Filter box, column header and about three rows: the list never shrinks below this when stacked.
    private const double ListPaneMinHeight = 180;

    private static FilePickerFileType CommentFiles => new(Strings.CommentFiles)
    {
        Patterns = ["*.xml", "*.json", "*.txt", "*.tsv", "*.csv"],
    };

    private static readonly IValueConverter s_brushConverter =
        new FuncValueConverter<Color, IBrush>(c => new SolidColorBrush(c));

    private static readonly IValueConverter s_isZero = new FuncValueConverter<int, bool>(n => n == 0);

    private static readonly IValueConverter s_isPositive = new FuncValueConverter<int, bool>(n => n > 0);

    private readonly ListBox _list;
    private readonly Button _deleteButton;
    private readonly Button _locateButton;
    private readonly Grid _body;
    private readonly Control _detailNone;
    private readonly Control _detailMulti;
    private readonly TextBlock _detailMultiText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Control _detailSingle;
    private readonly Border _detailPane;
    private readonly List<TextBox> _detailFields = [];
    private readonly List<IDisposable> _subscriptions = [];
    private DanmakuTabViewModel? _viewModel;
    private bool _syncingSelection;
    private bool _wide = true;
    private bool _showDetail;
    private bool _layoutApplied;

    public DanmakuTabView()
    {
        _list = new ListBox
        {
            SelectionMode = SelectionMode.Multiple,
            Background = Brushes.Transparent,
            // A row has 2 px around its fill, which starts and ends where the fields do.
            Margin = new Thickness(Gap - 2, 0),
            ItemTemplate = new FuncDataTemplate<CommentRowViewModel>(BuildRow, supportsRecycling: true),
            [!ItemsControl.ItemsSourceProperty] = new Binding(nameof(DanmakuTabViewModel.Rows)),
        };
        // Compact rows: a comment list is long, and each row is one line.
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(PaddingProperty, new Thickness(FieldTextInset, 4)),
                new Setter(MinHeightProperty, 0d),
            },
        });
        _list.KeyDown += OnListKeyDown;
        _list.SelectionChanged += OnSelectionChanged;
        _list.DoubleTapped += OnListDoubleTapped;

        _deleteButton = IconButton(Icon.Delete, Strings.DeleteShortcut, DeleteSelected);
        _deleteButton.IsEnabled = false;
        _locateButton = IconButton(Icon.TargetArrow, Strings.SelectInTimeline, () => ViewModel?.SelectTargetInTimeline());

        _detailNone = Secondary(Strings.SelectComment);
        _detailMulti = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _detailMultiText, TextButton(Strings.Delete, DeleteSelected) },
        };
        _detailSingle = BuildDetailForm();

        // The fields lie on the bare panel, which a line divides from the list.
        _detailPane = new Border
        {
            IsVisible = false,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = new Panel { Margin = new Thickness(Gap), Children = { _detailNone, _detailMulti, _detailSingle } },
            },
        };
        WithResource(_detailPane, Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");

        _body = new Grid();
        _body.Children.Add(BuildListPane());
        _body.Children.Add(_detailPane);
        _body[!IsVisibleProperty] = new Binding("Target.Value") { Converter = ObjectConverters.IsNotNull };

        var noTarget = new EmptyState
        {
            Icon = new FluentIcon { Icon = Icon.CommentMultiple },
            [!EmptyState.TitleProperty] = new Binding("TargetMessage.Value"),
            [!IsVisibleProperty] = new Binding("Target.Value") { Converter = ObjectConverters.IsNull },
        };

        TextBlock status = Secondary();
        status.Margin = new Thickness(Gap, Gap, Gap, 0);
        status[!TextBlock.TextProperty] = new Binding("Status.Value");
        status[!IsVisibleProperty] = new Binding("Status.Value") { Converter = StringConverters.IsNotNullOrEmpty };

        var content = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(status, Dock.Top);
        content.Children.Add(status);
        content.Children.Add(new Panel { Children = { _body, noTarget } });

        var editorPage = new DockPanel { LastChildFill = true };
        ToolTabBar bar = BuildEditorBar();
        DockPanel.SetDock(bar, Dock.Top);
        editorPage.Children.Add(bar);
        editorPage.Children.Add(content);
        editorPage[!IsVisibleProperty] = new Binding("IsImportPageOpen.Value") { Converter = BoolConverters.Not };

        Control importPage = BuildImportPage();
        importPage[!IsVisibleProperty] = new Binding("IsImportPageOpen.Value");

        Content = new Panel { Children = { editorPage, importPage } };

        ApplyLayout(wide: true, showDetail: false);
        UpdateDetail();
    }

    private DanmakuTabViewModel? ViewModel => DataContext as DanmakuTabViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
            _viewModel.RowFocusRequested -= OnRowFocusRequested;
        foreach (IDisposable subscription in _subscriptions)
            subscription.Dispose();
        _subscriptions.Clear();

        _viewModel = ViewModel;
        if (_viewModel != null)
        {
            _viewModel.RowFocusRequested += OnRowFocusRequested;
            // The tab does not follow the timeline selection; the locate button says which element it edits.
            _subscriptions.Add(_viewModel.TargetDescription.Subscribe(description =>
                ToolTip.SetTip(_locateButton, string.IsNullOrEmpty(description) ? Strings.SelectInTimeline : string.Format(Strings.SelectTargetInTimeline, description))));
            _subscriptions.Add(_viewModel.TotalCount.Subscribe(count => ApplyLayout(_wide, showDetail: count > 0)));
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyLayout(e.NewSize.Width >= WideLayoutMinWidth, _showDetail);
    }

    // Side by side when there is room (the tab docks under the timeline by default), stacked when narrow.
    private void ApplyLayout(bool wide, bool showDetail)
    {
        if (_layoutApplied && _wide == wide && _showDetail == showDetail)
            return;

        _layoutApplied = true;
        _wide = wide;
        _showDetail = showDetail;
        Control list = _body.Children[0];
        Control detail = _detailPane;
        detail.IsVisible = showDetail;
        _detailPane.BorderThickness = wide ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
        if (wide)
        {
            _body.RowDefinitions = [];
            _body.ColumnDefinitions = new ColumnDefinitions(showDetail ? $"*,{DetailWidth}" : "*,0");
            Grid.SetRow(detail, 0);
            Grid.SetColumn(detail, 1);
        }
        else
        {
            // The list and the editor share the height and each scrolls; an Auto editor row would take all of it,
            // squeezing the list to nothing and cutting the editor off.
            _body.ColumnDefinitions = [];
            _body.RowDefinitions = showDetail
                ? [new RowDefinition(2, GridUnitType.Star) { MinHeight = ListPaneMinHeight }, new RowDefinition(3, GridUnitType.Star)]
                : new RowDefinitions("*,0");
            Grid.SetRow(detail, 1);
            Grid.SetColumn(detail, 0);
        }

        Grid.SetRow(list, 0);
        Grid.SetColumn(list, 0);
    }

    // ---------------------------------------------------------------- editor page

    private ToolTabBar BuildEditorBar()
    {
        TextBlock count = Secondary();
        count.VerticalAlignment = VerticalAlignment.Center;
        count.Margin = new Thickness(0, 0, 4, 0);
        count[!TextBlock.TextProperty] = new Binding("Summary.Value");

        var export = new MenuItem { Header = Strings.ExportToFile };
        export.Click += (_, _) => ExportAsync();
        var clear = new MenuItem { Header = Strings.DeleteAll };
        clear.Click += (_, _) => ViewModel?.ClearAll();
        Button more = IconButton(Icon.MoreVertical, Strings.More, () => { });
        more.Flyout = new MenuFlyout { Items = { export, new Separator(), clear } };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                count,
                IconButton(Icon.Add, Strings.Add, () => ViewModel?.AddAtCurrentTime()),
                _deleteButton,
                IconButton(Icon.ArrowDownload, Strings.ImportComments, () => ViewModel?.OpenImportPage()),
                _locateButton,
                more,
            },
            [!IsVisibleProperty] = new Binding("Target.Value") { Converter = ObjectConverters.IsNotNull },
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(actions, 1);
        row.Children.Add(BarTitle(Strings.Danmaku));
        row.Children.Add(actions);
        return ToolBar(row);
    }

    private Control BuildListPane()
    {
        var filter = new TextBox
        {
            PlaceholderText = Strings.Filter,
            InnerLeftContent = new FluentIcon { Icon = Icon.Search, FontSize = 16, Margin = new Thickness(FieldTextInset - 1, 0, 0, 0), Opacity = 0.6 },
            Margin = new Thickness(Gap),
            [!TextBox.TextProperty] = new Binding("Filter.Value") { Mode = BindingMode.TwoWay },
        };
        filter.Classes.Add("clearButton");

        Grid header = Columns(Secondary(Strings.Time), Secondary(Strings.Position), Secondary(Strings.Size), Secondary(Strings.Color), Secondary(Strings.Text));
        header.Margin = new Thickness(Gap + FieldTextInset, 0, Gap + FieldTextInset, 4);

        Button import = TextButton(Strings.Import, () => ViewModel?.OpenImportPage(), accent: true);
        import[!IsVisibleProperty] = new Binding("TotalCount.Value") { Converter = s_isZero };
        var empty = new EmptyState
        {
            Icon = new FluentIcon { Icon = Icon.Comment },
            Content = import,
            [!EmptyState.TitleProperty] = new Binding("EmptyMessage.Value"),
            [!IsVisibleProperty] = new Binding("EmptyMessage.Value") { Converter = StringConverters.IsNotNullOrEmpty },
        };

        var pane = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(filter, Dock.Top);
        DockPanel.SetDock(header, Dock.Top);
        pane.Children.Add(filter);
        pane.Children.Add(header);
        pane.Children.Add(new Panel { Children = { _list, empty } });
        return pane;
    }

    private static Grid Columns(params Control[] cells)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions($"{TimeWidth},{PositionWidth},{SizeWidth},{ColorWidth},*"),
        };
        for (int i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }

        return grid;
    }

    private static Control BuildRow(CommentRowViewModel row, INameScope scope)
    {
        TextBlock Cell(string path, bool secondary = false)
        {
            TextBlock cell = secondary ? Secondary() : new TextBlock();
            cell.FontSize = 14;
            cell.TextWrapping = TextWrapping.NoWrap;
            cell.VerticalAlignment = VerticalAlignment.Center;
            cell.TextTrimming = TextTrimming.CharacterEllipsis;
            cell[!TextBlock.TextProperty] = new Binding(path);
            return cell;
        }

        Border swatch = Swatch();
        swatch.HorizontalAlignment = HorizontalAlignment.Left;

        return Columns(
            Cell(nameof(CommentRowViewModel.TimeText), secondary: true),
            Cell(nameof(CommentRowViewModel.PositionName), secondary: true),
            Cell(nameof(CommentRowViewModel.SizeName), secondary: true),
            swatch,
            Cell(nameof(CommentRowViewModel.SingleLineText)));
    }

    private Control BuildDetailForm()
    {
        TextBox time = TextField(Strings.Time, Field(nameof(CommentRowViewModel.TimeText)), new StackPanel
        {
            Orientation = Orientation.Horizontal,
            // The middle of the last icon is 18 px from the edge of a field, and the next one 28 px before it.
            Margin = new Thickness(2, 0, -7, 0),
            Children =
            {
                IconButton(Icon.ClockArrowDownload, Strings.SetTimeToPlayhead, () => WithRow(r => ViewModel?.SetTimeToPlayhead(r))),
                IconButton(Icon.ArrowStepIn, Strings.SeekToTime, () => WithRow(r => ViewModel?.Seek(r))),
            },
        });

        var palette = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0) };
        foreach ((string name, string displayName, Beutl.Media.Color color) in CommentCommands.StandardColors)
        {
            var swatch = new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B)),
            };
            WithResource(swatch, Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
            var button = new Button { MinWidth = 0, Content = swatch };
            WithResource(button, StyledElement.ThemeProperty, "ToolTabBarIconButtonTheme");
            ToolTip.SetTip(button, displayName);
            string value = name == "white" ? "" : CommentCommands.FormatColor(color);
            button.Click += (_, _) => WithRow(r => r.ColorText = value);
            palette.Children.Add(button);
        }

        Border current = Swatch();
        current.Margin = new Thickness(Gap, 0, 0, 0);
        TextBox colorText = TextField(Strings.Color, Field(nameof(CommentRowViewModel.ColorText)), current);
        colorText.PlaceholderText = Strings.ColorWhite;
        ToolTip.SetTip(colorText, Strings.ColorInputHint);

        TextBox text = Field(nameof(CommentRowViewModel.Text));
        text.MinHeight = 40;
        ToolTip.SetTip(text, Strings.NewLineHint);

        return new FieldsPanel
        {
            Children =
            {
                FillRow(time),
                ChoiceField(Strings.Position, Choice(DanmakuTabViewModel.PositionNames, nameof(CommentRowViewModel.PositionIndex))),
                ChoiceField(Strings.Size, Choice(DanmakuTabViewModel.SizeNames, nameof(CommentRowViewModel.SizeIndex))),
                FillRow(colorText),
                FillRow(palette),
                FillRow(MultilineField(Strings.Text, text)),
            },
        };
    }

    private static Control FillRow(Control field)
    {
        FieldsPanel.SetFillsRow(field, true);
        return field;
    }

    private static ComboBox Choice(IReadOnlyList<string> items, string path) => new()
    {
        ItemsSource = items,
        [!Avalonia.Controls.Primitives.SelectingItemsControl.SelectedIndexProperty] = new Binding(path) { Mode = BindingMode.TwoWay },
    };

    // The colour of a comment, as in its row of the list and at the end of its field.
    private static Border Swatch()
    {
        var swatch = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            [!Border.BackgroundProperty] = new Binding(nameof(CommentRowViewModel.SwatchColor)) { Converter = s_brushConverter },
        };
        return WithResource(swatch, Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
    }

    private void WithRow(Action<CommentRowViewModel> action)
    {
        if (_detailSingle.DataContext is CommentRowViewModel row)
            action(row);
    }

    private TextBox Field(string path)
    {
        var box = new TextBox
        {
            [!TextBox.TextProperty] = new Binding(path) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
        };
        // Beutl moves the focus on when Enter is pressed anywhere in a text box, and would take the key from the buttons
        // at its end.
        TextBoxAttachment.SetEnterDownBehavior(box, TextBoxAttachment.EnterBehaviorMode.None);
        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || !box.IsFocused)
                return;

            e.Handled = true;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && box.TextWrapping == TextWrapping.Wrap)
            {
                // Shift+Enter breaks the line in the comment text.
                string current = box.Text ?? "";
                int start = Math.Min(box.SelectionStart, box.SelectionEnd);
                int end = Math.Max(box.SelectionStart, box.SelectionEnd);
                box.Text = current[..start] + "\n" + current[end..];
                box.CaretIndex = start + 1;
                return;
            }

            BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateSource();
        }, RoutingStrategies.Tunnel);
        _detailFields.Add(box);
        return box;
    }

    // ---------------------------------------------------------------- selection

    private IReadOnlyList<CommentRowViewModel> SelectedRows() =>
        _list.SelectedItems?.OfType<CommentRowViewModel>().ToArray() ?? [];

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection)
            return;

        // The editor still shows the previous comment; save what was typed into it before it switches.
        CommentRowViewModel[] wanted = SelectedRows().ToArray();
        DanmakuComment[] wantedComments = wanted.Select(r => r.Comment).ToArray();
        CommitPendingEdits();

        // Saving can move comments between rows (a time edit re-sorts the list); keep the clicked comments selected.
        if (!wanted.Select(r => r.Comment).SequenceEqual(wantedComments))
        {
            _syncingSelection = true;
            try
            {
                _list.SelectedItems!.Clear();
                foreach (CommentRowViewModel row in _list.Items.OfType<CommentRowViewModel>())
                {
                    if (wantedComments.Any(c => ReferenceEquals(c, row.Comment)))
                        _list.SelectedItems.Add(row);
                }
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        UpdateDetail();
    }

    private void OnRowFocusRequested(CommentRowViewModel row)
    {
        if (_syncingSelection)
            return;

        // Raised from inside a binding update; select once that update has finished.
        Dispatcher.UIThread.Post(() =>
        {
            if (!_list.Items.Contains(row))
                return;

            _list.SelectedItems!.Clear();
            _list.SelectedItem = row;
            _list.ScrollIntoView(row);
        });
    }

    private void UpdateDetail()
    {
        IReadOnlyList<CommentRowViewModel> rows = SelectedRows();
        _detailNone.IsVisible = rows.Count == 0;
        _detailMulti.IsVisible = rows.Count > 1;
        _detailMultiText.Text = string.Format(Strings.SelectedCommentCount, rows.Count);
        _detailSingle.IsVisible = rows.Count == 1;
        _detailSingle.DataContext = rows.Count == 1 ? rows[0] : null;
        _deleteButton.IsEnabled = rows.Count > 0;
    }

    private void CommitPendingEdits()
    {
        if (_detailSingle.DataContext is not CommentRowViewModel)
            return;

        _syncingSelection = true;
        try
        {
            foreach (TextBox box in _detailFields)
                BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateSource();
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete)
        {
            DeleteSelected();
            e.Handled = true;
        }
    }

    private void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { } vm && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is CommentRowViewModel row)
            vm.Seek(row);
    }

    private void DeleteSelected()
    {
        if (ViewModel is { } vm && SelectedRows() is { Count: > 0 } rows)
            vm.Delete(rows);
    }

    // ---------------------------------------------------------------- import page

    private Control BuildImportPage()
    {
        TextBox url = TextField("URL", new TextBox { PlaceholderText = Strings.SourceUrlHint });
        url[!TextBox.TextProperty] = new Binding("Url.Value") { Mode = BindingMode.TwoWay };
        // Beutl moves the focus on when Enter is pressed in a text box, and would take the key from the download.
        TextBoxAttachment.SetEnterDownBehavior(url, TextBoxAttachment.EnterBehaviorMode.None);
        url.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && ViewModel is { } vm)
            {
                e.Handled = true;
                await vm.DownloadAsync();
            }
        };
        Button download = TextButton(Strings.Download, async () => await (ViewModel?.DownloadAsync() ?? Task.CompletedTask), accent: true);
        download[!IsEnabledProperty] = new Binding("IsDownloading.Value") { Converter = BoolConverters.Not };
        // As high as the field beside it. Japanese text has high lines, which a button grows with.
        download.Padding = new Thickness(FieldTextInset, 0);
        download.VerticalContentAlignment = VerticalAlignment.Center;
        WithResource(download, HeightProperty, "PropertyFieldHeight");
        var urlRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = Gap };
        Grid.SetColumn(download, 1);
        urlRow.Children.Add(url);
        urlRow.Children.Add(download);

        Border file = ButtonField(Strings.File, Strings.ChooseFile, Icon.FolderOpen, ImportAsync);
        ToolTip.SetTip(file, Strings.FileFormats);

        Border mode = ChoiceField(Strings.ExistingComments, new ComboBox
        {
            ItemsSource = new[] { Strings.Replace, Strings.Append },
            [!Avalonia.Controls.Primitives.SelectingItemsControl.SelectedIndexProperty] = new Binding("ReplaceOnImport.Value") { Mode = BindingMode.TwoWay, Converter = ReplaceModeConverter.Instance },
        });

        // What is wrong, below the fields and under their names.
        TextBlock notice = Secondary();
        notice.Margin = new Thickness(FieldTextInset, -4, FieldTextInset, 0);
        WithResource(notice, TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        notice[!TextBlock.TextProperty] = new Binding("ImportNotice.Value");
        notice[!IsVisibleProperty] = new Binding("ImportNotice.Value") { Converter = StringConverters.IsNotNullOrEmpty };

        Border history = Section(
            new ItemsControl
            {
                ItemTemplate = new FuncDataTemplate<ImportJobViewModel>(BuildJob, supportsRecycling: false),
                [!ItemsControl.ItemsSourceProperty] = new Binding(nameof(DanmakuTabViewModel.ImportJobs)),
            },
            Strings.History);
        history[!IsVisibleProperty] = new Binding("ImportJobs.Count") { Converter = s_isPositive };

        return BuildPage(Strings.ImportComments, new StackPanel
        {
            Children =
            {
                Section(new StackPanel { Spacing = Gap, Children = { urlRow, file, mode, notice } }, first: true),
                history,
            },
        });
    }

    // A full-tab page with a back button, like a browser's download page.
    private Control BuildPage(string title, Control content)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        TextBlock titleText = BarTitle(title);
        Grid.SetColumn(titleText, 1);
        row.Children.Add(IconButton(Icon.ArrowLeft, Strings.BackShortcut, () => ViewModel?.CloseImportPage()));
        row.Children.Add(titleText);
        ToolTabBar bar = ToolBar(row);

        var page = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(bar, Dock.Top);
        page.Children.Add(bar);
        page.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = content,
        });
        page.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                ViewModel?.CloseImportPage();
                e.Handled = true;
            }
        };
        return page;
    }

    private static Control BuildJob(ImportJobViewModel job, INameScope scope)
    {
        TextBlock message = Secondary();
        message[!TextBlock.TextProperty] = new Binding(nameof(ImportJobViewModel.Message));
        TextBlock caption = Secondary();
        caption[!TextBlock.TextProperty] = new Binding(nameof(ImportJobViewModel.Caption));
        var details = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TrimmedTextBlock { [!TextBlock.TextProperty] = new Binding(nameof(ImportJobViewModel.Title)) },
                caption,
                message,
                new ProgressBar { IsIndeterminate = true, Margin = new Thickness(0, 4, 0, 0), [!IsVisibleProperty] = new Binding(nameof(ImportJobViewModel.IsRunning)) },
            },
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        row.Children.Add(details);
        StatusLabel state = StateLabel(job);
        Grid.SetColumn(state, 1);
        row.Children.Add(state);
        if (job.CanCancel)
        {
            Button cancel = IconButton(Icon.Dismiss, Strings.Cancel, job.Cancel);
            cancel.VerticalAlignment = VerticalAlignment.Top;
            cancel[!IsVisibleProperty] = new Binding(nameof(ImportJobViewModel.IsRunning));
            Grid.SetColumn(cancel, 2);
            row.Children.Add(cancel);
        }

        row.Margin = new Thickness(0, 4, 0, 8);
        return row;
    }

    private static StatusLabel StateLabel(ImportJobViewModel job)
    {
        // As high as the first line of the row, which it says the state of.
        var label = new StatusLabel { VerticalAlignment = VerticalAlignment.Top };

        void Update()
        {
            (label.Text, label.Kind) = job.State switch
            {
                ImportJobState.Running => (Strings.StateDownloading, StatusLabelKind.Accent),
                ImportJobState.Succeeded => (Strings.StateCompleted, StatusLabelKind.Success),
                ImportJobState.Failed => (Strings.StateFailed, StatusLabelKind.Critical),
                _ => (Strings.StateCanceled, StatusLabelKind.Neutral),
            };
        }

        Update();
        job.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ImportJobViewModel.State))
                Update();
        };
        return label;
    }

    // ---------------------------------------------------------------- files

    private async void ImportAsync()
    {
        if (ViewModel is not { } vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;

        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Strings.OpenCommentFile,
            AllowMultiple = false,
            FileTypeFilter = [CommentFiles, FilePickerFileTypes.All],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            vm.ImportFile(path);
    }

    private async void ExportAsync()
    {
        if (ViewModel is not { } vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;

        IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Strings.ExportComments,
            SuggestedFileName = "comments.txt",
            DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType(Strings.TextCommentFiles) { Patterns = ["*.txt"] }],
        });
        if (file?.TryGetLocalPath() is { } path)
            vm.ExportFile(path);
    }

    /// <summary>Index 0 replaces the comments; index 1 appends to them.</summary>
    private sealed class ReplaceModeConverter : IValueConverter
    {
        public static readonly ReplaceModeConverter Instance = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is false ? 1 : 0;

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is int index ? index == 0 : BindingOperations.DoNothing;
    }
}
