using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensibility;
using Beutl.Extensions.Danmaku.Comments;
using Beutl.Extensions.Danmaku.Properties;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Extensions.Danmaku.Editing;

/// <summary>Shows how many comments the object holds; they are edited in the "コメント弾幕" tool tab.</summary>
[Export]
public sealed class CommentListPropertyEditorExtension : PropertyEditorExtension
{
    public override string Name => "Danmaku comment list editor";

    public override string DisplayName => Strings.CommentListEditor;

    protected override void RegisterEditors(PropertyEditorRegistry registry)
    {
        registry.Register<DanmakuCommentList, Context>(adapter => new Context(this, adapter), context => new Summary(context));
    }

    internal sealed class Context(PropertyEditorExtension extension, IPropertyAdapter<DanmakuCommentList> adapter) : IPropertyEditorContext
    {
        public PropertyEditorExtension Extension { get; } = extension;

        public IPropertyAdapter<DanmakuCommentList> Adapter { get; } = adapter;

        /// <summary>The editor hosting the property panel, or null where there is none (settings, node graph).</summary>
        public IEditorContext? EditorContext { get; private set; }

        /// <summary>The object whose comments the property holds; the tab opens for exactly this object.</summary>
        public Graphics.DanmakuDrawable? Owner =>
            (Adapter as Beutl.PropertyAdapters.EnginePropertyAdapter<DanmakuCommentList>)?.Object as Graphics.DanmakuDrawable;

        public void Accept(IPropertyEditorContextVisitor visitor)
        {
            visitor.Visit(this);
            if (visitor is IServiceProvider services)
                EditorContext = services.GetService(typeof(IEditorContext)) as IEditorContext;
        }

        public void WriteToJson(JsonObject json)
        {
        }

        public void ReadFromJson(JsonObject json)
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Laid out like Beutl's own property editors. In the element panel it is a field with the name inside the box, as
    /// the settings Beutl opens in a tool tab are there. Elsewhere, such as in the list of all properties, it is a row:
    /// the name on the left, the value on the right, and room for the ⋮ menu the host gives its built-in editors, so
    /// the value lines up with the rows around it.
    /// </summary>
    private sealed class Summary : UserControl
    {
        // Beutl's PropertyEditor: a 4px side margin, a 4px header inset, a splitter column, a 4px value margin,
        // and a 24px menu button with a 4px right margin.
        private const double MenuColumnWidth = 28;

        // What the element panel lays its fields out in. The host does not tell an extension where its editor is shown.
        private const string FieldsPanelTypeName = "Beutl.Editor.Components.PropertyEditors.Views.PropertyFieldsPanel";

        private readonly Context _context;
        private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly Button _edit = new();
        private IDisposable? _subscription;

        public Summary(Context context)
        {
            _context = context;
            MinWidth = 200;
            ToolTip.SetTip(_edit, Strings.EditCommentsDescription);
            AutomationProperties.SetName(_edit, Strings.Edit);
            _edit.Click += (_, _) =>
            {
                if (_context.EditorContext is { } editor && _context.Owner is { } drawable)
                    DanmakuTabExtension.Open(editor, drawable);
            };
        }

        private TextBlock Header()
        {
            var header = new TextBlock
            {
                Text = _context.Adapter.DisplayName,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (_context.Adapter.Description is { Length: > 0 } description)
                ToolTip.SetTip(header, description);
            return header;
        }

        // The whole field is the button that opens the tab. It still says "Edit", which the tab and the README name.
        private Border Field()
        {
            var open = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Margin = new Thickness(4, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = Strings.Edit, VerticalAlignment = VerticalAlignment.Center },
                    new FluentIcon { Icon = Icon.Open, FontSize = 16 },
                },
            };
            BeutlUi.WithResource(open, TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
            DockPanel.SetDock(open, Dock.Right);
            TextBlock header = BeutlUi.WithResource(Header(), ThemeProperty, "PropertyFieldName");
            var inside = new PropertyFieldPanel { Margin = new Thickness(0, 0, 8, 0), Children = { header, _count } };
            _edit.Content = new DockPanel { Children = { open, inside } };
            BeutlUi.WithResource(_edit, ThemeProperty, "PropertyFieldButton");
            return BeutlUi.WithResource(new Border { Child = _edit }, ThemeProperty, "PropertyFieldBorder");
        }

        private Grid Row()
        {
            Margin = new Thickness(4, 0);
            TextBlock header = Header();
            header.Margin = new Thickness(4, 0, 0, 0);
            header.HorizontalAlignment = HorizontalAlignment.Left;
            _count.Margin = new Thickness(2, 0, 0, 0);
            _edit.Content = Strings.Edit;
            _edit.VerticalAlignment = VerticalAlignment.Center;

            var value = new Grid
            {
                Margin = new Thickness(4),
                MinWidth = 120,
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 4,
            };
            Grid.SetColumn(_edit, 1);
            value.Children.Add(_count);
            value.Children.Add(_edit);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions($"*,6,*,{MenuColumnWidth}") };
            Grid.SetColumn(value, 2);
            row.Children.Add(header);
            row.Children.Add(value);
            return row;
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            Content ??= this.GetVisualAncestors().Any(a => a.GetType().FullName == FieldsPanelTypeName)
                ? Field()
                : Row();
            // Accept runs after the control is created, so read the editor when the row is shown.
            _edit.IsEnabled = _context.EditorContext != null && _context.Owner != null;
            _subscription = _context.Adapter.GetObservable().Subscribe(new Observer(this));
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _subscription?.Dispose();
            _subscription = null;
        }

        private sealed class Observer(Summary owner) : IObserver<DanmakuCommentList?>
        {
            public void OnNext(DanmakuCommentList? value) =>
                Dispatcher.UIThread.Post(() => owner._count.Text = string.Format(Strings.CommentCount, value?.Count ?? 0));

            public void OnError(Exception error)
            {
            }

            public void OnCompleted()
            {
            }
        }
    }
}
