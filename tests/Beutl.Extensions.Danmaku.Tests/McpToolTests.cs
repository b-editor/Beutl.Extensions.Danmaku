using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Extensibility;
using Beutl.Extensions.Danmaku.Comments;
using Beutl.Extensions.Danmaku.Download;
using Beutl.Extensions.Danmaku.Graphics;
using Beutl.Extensions.Danmaku.Mcp;
using Beutl.ProjectSystem;

namespace Beutl.Extensions.Danmaku.Tests;

// Beutl runs extension tools on the UI thread.
public class McpToolTests
{
    private static async Task<McpToolResult> CallAsync(
        EditorFixture f, string tool, object? arguments = null, DanmakuMcpToolExtension? extension = null,
        bool withEditor = true)
    {
        JsonElement args = JsonSerializer.SerializeToElement(arguments ?? new { });
        var call = new McpToolCall(tool, args, withEditor ? f.Context : null, new FakeServices());
        return await (extension ?? new DanmakuMcpToolExtension()).InvokeAsync(call, CancellationToken.None);
    }

    private static JsonElement Result(McpToolResult result)
    {
        Assert.That(result.IsError, Is.False, () => ((McpTextContent)result.Content[0]).Text);
        return result.StructuredContent!.Value;
    }

    private static string ErrorText(McpToolResult result)
    {
        Assert.That(result.IsError, Is.True);
        return ((McpTextContent)result.Content[0]).Text;
    }

    [Test]
    public void ToolsAreValidAndPrefixed()
    {
        IReadOnlyList<McpToolDefinition> tools = new DanmakuMcpToolExtension().Tools;
        Assert.That(tools.Select(t => t.Name), Is.Unique.And.All.StartWith("Beutl.Extensions.Danmaku."));
        Assert.That(tools.Where(t => t.Name is "Beutl.Extensions.Danmaku.list_objects" or "Beutl.Extensions.Danmaku.read_comments").Select(t => t.ReadOnlyHint),
            Is.All.True);
        Assert.That(tools.All(t => !t.InputSchema.TryGetProperty("properties", out JsonElement p) || !p.TryGetProperty("instanceId", out _)));
    }

    [AvaloniaTest]
    public async Task ListObjectsDescribesEveryDanmakuObject()
    {
        using var f = new EditorFixture();
        DanmakuDrawable other = f.AddDanmaku("", TimeSpan.FromSeconds(20));

        JsonElement result = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.list_objects"));

        JsonElement[] objects = result.GetProperty("objects").EnumerateArray().ToArray();
        Assert.That(result.GetProperty("sceneId").GetString(), Is.EqualTo(f.Scene.Id.Value.ToString()));
        Assert.That(objects, Has.Length.EqualTo(2));
        Assert.That(objects[0].GetProperty("objectId").GetString(), Is.EqualTo(f.Drawable.Id.Value.ToString()));
        Assert.That(objects[0].GetProperty("elementId").GetString(), Is.EqualTo(f.Element.Id.Value.ToString()));
        Assert.That(objects[0].GetProperty("startSeconds").GetDouble(), Is.EqualTo(1));
        Assert.That(objects[0].GetProperty("commentCount").GetInt32(), Is.EqualTo(3));
        Assert.That(objects[0].GetProperty("lastCommentSeconds").GetDouble(), Is.EqualTo(3));
        // The last comment, fixed at the top for 3 seconds, leaves the screen at 6 s.
        Assert.That(objects[0].GetProperty("originalDurationSeconds").GetDouble(), Is.EqualTo(6));
        Assert.That(objects[1].GetProperty("objectId").GetString(), Is.EqualTo(other.Id.Value.ToString()));
        Assert.That(objects[1].TryGetProperty("originalDurationSeconds", out _), Is.False);
    }

    [AvaloniaTest]
    public async Task ToolsNeedAnOpenEditor()
    {
        using var f = new EditorFixture();
        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.list_objects", withEditor: false)), Does.Contain("Open a scene"));
        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.edit_comments", new { clear = true }, withEditor: false)),
            Does.Contain("Open a scene"));
    }

    // The MCP server that runs without the editor has no UI thread and no Avalonia: a call there answers with an error
    // and touches neither.
    [Test]
    public async Task EveryToolAnswersWithoutAnEditorOnAThreadPoolThread()
    {
        string path = Path.Combine(Path.GetTempPath(), $"danmaku-no-editor-{Guid.NewGuid():N}.txt");
        var calls = new (string Tool, object Arguments)[]
        {
            (DanmakuMcpToolExtension.ListObjectsTool, new { }),
            (DanmakuMcpToolExtension.ReadCommentsTool, new { }),
            (DanmakuMcpToolExtension.EditCommentsTool, new { clear = true }),
            (DanmakuMcpToolExtension.ImportFileTool, new { path }),
            (DanmakuMcpToolExtension.DownloadTool, new { url = "https://www.twitch.tv/videos/1" }),
            (DanmakuMcpToolExtension.ExportFileTool, new { path }),
        };

        foreach ((string tool, object arguments) in calls)
        {
            McpToolResult result = await Task.Run(async () => await new DanmakuMcpToolExtension().InvokeAsync(
                new McpToolCall(tool, JsonSerializer.SerializeToElement(arguments), null, new FakeServices()),
                CancellationToken.None));

            Assert.That(ErrorText(result), Does.Contain("Open a scene"), tool);
        }

        Assert.That(File.Exists(path), Is.False);
    }

    [Test]
    public void CapabilitiesNameTheEditor()
    {
        Assert.That(new DanmakuMcpToolExtension().Capabilities, Does.Contain("Beutl editor"));
    }

    [AvaloniaTest]
    public async Task ReadCommentsFiltersAndPages()
    {
        using var f = new EditorFixture("1.0\t\tいち\n2.0\tred big\t赤いコメント\n3.0\tue\tさん\n4.0\t\tよん");

        JsonElement page = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.read_comments", new { limit = 2 }));
        Assert.That(page.GetProperty("totalCount").GetInt32(), Is.EqualTo(4));
        Assert.That(page.GetProperty("nextOffset").GetInt32(), Is.EqualTo(2));
        JsonElement red = page.GetProperty("comments")[1];
        Assert.That(red.GetProperty("index").GetInt32(), Is.EqualTo(1));
        Assert.That(red.GetProperty("color").GetString(), Is.EqualTo("#FF0000"));
        Assert.That(red.GetProperty("size").GetString(), Is.EqualTo("big"));

        JsonElement filtered = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.read_comments", new { startSeconds = 2.5, query = "ん" }));
        Assert.That(filtered.GetProperty("comments").EnumerateArray().Select(c => c.GetProperty("index").GetInt32()),
            Is.EqualTo(new[] { 2, 3 }));
        Assert.That(filtered.GetProperty("comments")[0].GetProperty("position").GetString(), Is.EqualTo("top"));
        Assert.That(filtered.TryGetProperty("nextOffset", out _), Is.False);
    }

    [AvaloniaTest]
    public async Task TheTargetIsChosenByObjectOrElementId()
    {
        using var f = new EditorFixture();
        DanmakuDrawable other = f.AddDanmaku("5.0\t\tべつ", TimeSpan.FromSeconds(20));
        Element otherElement = other.FindHierarchicalParent<Element>()!;

        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.read_comments")), Does.Contain("2 danmaku objects"));
        JsonElement byElement = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.read_comments", new { id = otherElement.Id.Value.ToString() }));
        Assert.That(byElement.GetProperty("objectId").GetString(), Is.EqualTo(other.Id.Value.ToString()));
        JsonElement byObject = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.read_comments", new { id = f.Drawable.Id.Value.ToString() }));
        Assert.That(byObject.GetProperty("totalCount").GetInt32(), Is.EqualTo(3));
        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.read_comments", new { id = Guid.NewGuid().ToString() })),
            Does.Contain("No danmaku object"));
    }

    [AvaloniaTest]
    public async Task EditCommentsIsOneUndoableStep()
    {
        using var f = new EditorFixture();
        DanmakuCommentList before = f.Drawable.Comments.Value;

        JsonElement result = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.edit_comments", new
        {
            remove = new[] { 0 },
            update = new object[] { new { index = 1, text = "直した", color = (string?)null, position = "bottom" } },
            add = new object[] { new { timeSeconds = 0.5, text = "最初", size = "small", color = "cyan" } },
        }));

        Assert.That(f.Texts, Is.EqualTo(new[] { "最初", "直した", "さん" }));
        DanmakuComment fixedComment = f.Drawable.Comments.Value[1];
        Assert.That(fixedComment.Color, Is.Null);
        Assert.That(fixedComment.Position, Is.EqualTo(CommentPosition.Bottom));
        Assert.That(fixedComment.Time, Is.EqualTo(TimeSpan.FromSeconds(2)));
        Assert.That(f.Drawable.Comments.Value[0].Size, Is.EqualTo(CommentSize.Small));
        Assert.That(result.GetProperty("addedIndices").EnumerateArray().Select(e => e.GetInt32()), Is.EqualTo(new[] { 0 }));
        Assert.That(result.GetProperty("commentCount").GetInt32(), Is.EqualTo(3));

        Assert.That(f.History.Undo(), Is.True);
        Assert.That(f.Drawable.Comments.Value, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task InvalidEditsChangeNothing()
    {
        using var f = new EditorFixture();
        DanmakuCommentList before = f.Drawable.Comments.Value;

        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.edit_comments", new { remove = new[] { 3 } })), Does.Contain("out of range"));
        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.edit_comments", new
        {
            remove = new[] { 0 },
            update = new object[] { new { index = 0, text = "x" } },
        })), Does.Contain("more than once"));
        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.edit_comments", new
        {
            add = new object[] { new { timeSeconds = 1, text = "x", color = "rainbow" } },
        })), Does.Contain("not a colour"));
        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.edit_comments", new { clear = true, remove = new[] { 0 } })),
            Does.Contain("clear"));

        Assert.That(f.Drawable.Comments.Value, Is.SameAs(before));
        Assert.That(f.History.CanUndo, Is.False);
    }

    [AvaloniaTest]
    public async Task ImportAndExportRoundTrip()
    {
        using var f = new EditorFixture();
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"mcp-{Guid.NewGuid():N}.txt");
        try
        {
            JsonElement exported = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.export_file", new { path }));
            Assert.That(exported.GetProperty("commentCount").GetInt32(), Is.EqualTo(3));
            string written = File.ReadAllText(path);

            // An existing file is replaced only when the agent asks for it.
            Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.export_file", new { path })), Does.Contain("already exists"));
            Assert.That(File.ReadAllText(path), Is.EqualTo(written));
            Result(await CallAsync(f, "Beutl.Extensions.Danmaku.export_file", new { path, overwrite = true }));

            Result(await CallAsync(f, "Beutl.Extensions.Danmaku.edit_comments", new { clear = true }));
            Assert.That(f.Drawable.Comments.Value.Count, Is.Zero);

            JsonElement imported = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.import_file", new { path }));
            Assert.That(imported.GetProperty("imported").GetInt32(), Is.EqualTo(3));
            Assert.That(f.Texts, Is.EqualTo(new[] { "いち", "赤いコメント", "さん" }));

            Result(await CallAsync(f, "Beutl.Extensions.Danmaku.import_file", new { path, mode = "append" }));
            Assert.That(f.Drawable.Comments.Value.Count, Is.EqualTo(6));
        }
        finally
        {
            File.Delete(path);
        }

        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.import_file", new { path })), Does.Contain("does not exist"));
        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.import_file", new { path = "relative.txt" })), Does.Contain("absolute"));
    }

    [AvaloniaTest]
    public async Task DownloadReplacesTheCommentsOfTheObject()
    {
        using var f = new EditorFixture();
        string? requested = null;
        var extension = new DanmakuMcpToolExtension(async (url, ct) =>
        {
            requested = url;
            await Task.Yield();
            return [new DanmakuComment(TimeSpan.FromSeconds(7), "ダウンロード")];
        });

        JsonElement result = Result(await CallAsync(f, "Beutl.Extensions.Danmaku.download_comments",
            new { url = "https://www.nicovideo.jp/watch/sm9" }, extension));

        Assert.That(requested, Is.EqualTo("https://www.nicovideo.jp/watch/sm9"));
        Assert.That(f.Texts, Is.EqualTo(new[] { "ダウンロード" }));
        Assert.That(result.GetProperty("mode").GetString(), Is.EqualTo("replace"));
        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.download_comments", new { url = "https://example.com/" }, extension)),
            Does.Contain("not a supported URL"));
    }

    [AvaloniaTest]
    public async Task DownloadFailsWhenTheObjectIsRemovedMeanwhile()
    {
        using var f = new EditorFixture();
        var extension = new DanmakuMcpToolExtension(async (_, _) =>
        {
            await Task.Yield();
            f.Scene.RemoveChild(f.Element);
            return [new DanmakuComment(TimeSpan.Zero, "遅れて届いた")];
        });

        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.download_comments",
            new { url = "https://youtu.be/dQw4w9WgXcQ" }, extension)), Does.Contain("removed"));
    }

    [AvaloniaTest]
    public async Task DownloadErrorsReachTheAgent()
    {
        using var f = new EditorFixture();
        var extension = new DanmakuMcpToolExtension((_, _) => throw new CommentDownloadException("yt-dlp is missing"));

        Assert.That(ErrorText(await CallAsync(f, "Beutl.Extensions.Danmaku.download_comments",
            new { url = "https://www.twitch.tv/videos/1" }, extension)), Is.EqualTo("yt-dlp is missing"));
    }

    private sealed class FakeServices : IEditorContextServices
    {
        public IExtensionProvider ExtensionProvider => throw new NotSupportedException();

        public bool TryGetService<T>([NotNullWhen(true)] out T? service)
            where T : class
        {
            service = null;
            return false;
        }
    }
}
