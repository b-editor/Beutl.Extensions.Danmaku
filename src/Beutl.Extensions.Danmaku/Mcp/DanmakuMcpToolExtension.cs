using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Extensibility;
using Beutl.Extensions.Danmaku.Comments;
using Beutl.Extensions.Danmaku.Download;
using Beutl.Extensions.Danmaku.Graphics;
using Beutl.Extensions.Danmaku.Properties;
using Beutl.ProjectSystem;

namespace Beutl.Extensions.Danmaku.Mcp;

/// <summary>
/// Gives AI agents tools on Beutl's live MCP endpoint to read, edit, import, download and export the comments of
/// the danmaku objects in a scene: during a turn of a Beutl Agent thread, the thread's own scene or another open
/// scene of its project; in any other call, the selected editor tab's. Every change is one undoable edit, as in the
/// tool tab.
/// </summary>
[Export]
public sealed class DanmakuMcpToolExtension : McpToolExtension
{
    // Beutl lists a tool as <package ID>.<name> unless the declared name already starts with the package ID, so the
    // names are declared in the listed form and the texts below can name the tools an agent sees.
    private const string ToolPrefix = "Beutl.Extensions.Danmaku.";

    internal const string ListObjectsTool = ToolPrefix + "list_objects";
    internal const string ReadCommentsTool = ToolPrefix + "read_comments";
    internal const string EditCommentsTool = ToolPrefix + "edit_comments";
    internal const string ImportFileTool = ToolPrefix + "import_file";
    internal const string DownloadTool = ToolPrefix + "download_comments";
    internal const string ExportFileTool = ToolPrefix + "export_file";

    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    // How long an edit waits for the user to finish a drag or another gesture in the editor.
    private static readonly TimeSpan s_editSessionWait = TimeSpan.FromSeconds(10);

    private const string IdProperty = $$"""
        "id": {
          "type": "string",
          "description": "The id of the danmaku object, or of the element that holds it, as {{ListObjectsTool}} returns. May be omitted when the scene has exactly one danmaku object."
        }
        """;

    private const string StyleProperties = """
        "position": { "type": "string", "enum": ["scroll", "top", "bottom"], "description": "scroll moves right to left; top and bottom stay fixed. Defaults to scroll." },
        "size": { "type": "string", "enum": ["medium", "big", "small"], "description": "Defaults to medium." },
        "color": { "type": ["string", "null"], "description": "A colour name (white, red, pink, orange, yellow, green, cyan, blue, purple, black) or #RRGGBB. null is the default white." }
        """;

    private static readonly McpToolDefinition[] s_tools =
    [
        new(ListObjectsTool,
            "Lists the danmaku (scrolling comment) objects of a scene in Beutl, with their ids, timing and comment counts. "
            + "The scene, which the other danmaku tools use too, is, during a turn of your Agent thread, the thread's own "
            + "scene or another open scene of its project; in any other call, the selected editor tab's. "
            + "Comment times count from the start of the element, shifted by timeOffsetSeconds. "
            + "originalDurationSeconds is the element length at which the last comment has left the screen.")
        {
            Title = "List danmaku objects",
            ReadOnlyHint = true,
        },
        new(ReadCommentsTool,
            "Reads the comments of a danmaku object, sorted by time. Filter by text or by time range and page with offset "
            + "and limit. Each comment's index is its position in the whole list, which " + EditCommentsTool + " takes; "
            + "indices change after every edit, so read again before the next edit by index.",
            Schema($$"""
                {
                  "type": "object",
                  "properties": {
                    {{IdProperty}},
                    "query": { "type": "string", "description": "Only comments whose text contains this, ignoring case." },
                    "startSeconds": { "type": "number", "description": "Only comments at or after this comment time." },
                    "endSeconds": { "type": "number", "description": "Only comments before this comment time." },
                    "offset": { "type": "integer", "minimum": 0, "description": "How many matching comments to skip. Defaults to 0." },
                    "limit": { "type": "integer", "minimum": 1, "maximum": {{MaxLimit}}, "description": "How many comments to return at most. Defaults to {{DefaultLimit}}." }
                  },
                  "additionalProperties": false
                }
                """))
        {
            Title = "Read danmaku comments",
            ReadOnlyHint = true,
        },
        new(EditCommentsTool,
            "Edits the comments of a danmaku object as one undoable step: removes and updates comments by index (from "
            + ReadCommentsTool + "), then adds new ones. With clear, every existing comment is removed first. "
            + "Times are in seconds from the start of the element (before timeOffsetSeconds). Returns the indices of the added comments.",
            Schema($$"""
                {
                  "type": "object",
                  "properties": {
                    {{IdProperty}},
                    "clear": { "type": "boolean", "description": "Removes every existing comment before adding. Cannot be combined with remove or update." },
                    "remove": { "type": "array", "items": { "type": "integer", "minimum": 0 }, "description": "Indices of the comments to remove." },
                    "update": {
                      "type": "array",
                      "description": "Changes to existing comments; fields that are left out keep their value.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "index": { "type": "integer", "minimum": 0 },
                          "timeSeconds": { "type": "number", "minimum": 0 },
                          "text": { "type": "string", "description": "Use \\n for a line break." },
                          {{StyleProperties}}
                        },
                        "required": ["index"],
                        "additionalProperties": false
                      }
                    },
                    "add": {
                      "type": "array",
                      "description": "New comments.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "timeSeconds": { "type": "number", "minimum": 0 },
                          "text": { "type": "string", "description": "Use \\n for a line break." },
                          {{StyleProperties}}
                        },
                        "required": ["timeSeconds", "text"],
                        "additionalProperties": false
                      }
                    }
                  },
                  "additionalProperties": false
                }
                """))
        {
            Title = "Edit danmaku comments",
            DestructiveHint = true,
        },
        new(ImportFileTool,
            "Imports a comment file into a danmaku object as one undoable step. Reads niconico XML (<chat vpos=…>), "
            + "JSON (including yt-dlp's *.comments.json and *.live_chat.json) and the tab-separated text format that "
            + ExportFileTool + " writes. mode replace (the default) replaces the comments; append adds to them.",
            Schema($$"""
                {
                  "type": "object",
                  "properties": {
                    {{IdProperty}},
                    "path": { "type": "string", "description": "The absolute path of the comment file." },
                    "mode": { "type": "string", "enum": ["replace", "append"], "description": "Defaults to replace." }
                  },
                  "required": ["path"],
                  "additionalProperties": false
                }
                """))
        {
            Title = "Import danmaku comments from a file",
            DestructiveHint = true,
        },
        new(DownloadTool,
            "Downloads the comments of a niconico video, or the chat replay of a YouTube live stream or premiere or a "
            + "Twitch VOD, into a danmaku object as one undoable step. niconico and YouTube need yt-dlp. A long stream "
            + "can take tens of seconds. mode replace (the default) replaces the comments; append adds to them.",
            Schema($$"""
                {
                  "type": "object",
                  "properties": {
                    {{IdProperty}},
                    "url": { "type": "string", "description": "The video URL, such as https://www.nicovideo.jp/watch/sm9, https://www.youtube.com/watch?v=… or https://www.twitch.tv/videos/…" },
                    "mode": { "type": "string", "enum": ["replace", "append"], "description": "Defaults to replace." }
                  },
                  "required": ["url"],
                  "additionalProperties": false
                }
                """))
        {
            Title = "Download danmaku comments",
            DestructiveHint = true,
            OpenWorldHint = true,
        },
        new(ExportFileTool,
            "Writes the comments of a danmaku object to a file in the tab-separated text format (UTF-8 with a BOM), "
            + "which " + ImportFileTool + " and the Danmaku tab read back. An existing file is kept unless overwrite is true.",
            Schema($$"""
                {
                  "type": "object",
                  "properties": {
                    {{IdProperty}},
                    "path": { "type": "string", "description": "The absolute path of the file to write." },
                    "overwrite": { "type": "boolean", "description": "Replaces the file when it already exists. Defaults to false." }
                  },
                  "required": ["path"],
                  "additionalProperties": false
                }
                """))
        {
            Title = "Export danmaku comments to a file",
            DestructiveHint = true,
        },
    ];

    private readonly DownloadFunc _download;

    public DanmakuMcpToolExtension()
        : this(null)
    {
    }

    internal DanmakuMcpToolExtension(DownloadFunc? download)
    {
        _download = download ?? ((url, ct) => new CommentDownloader().DownloadAsync(url, null, ct));
    }

    internal delegate Task<List<DanmakuComment>> DownloadFunc(string url, CancellationToken cancellationToken);

    public override string Name => "Danmaku MCP tools";

    public override string DisplayName => Strings.Danmaku;

    public override string? Capabilities =>
        "Reads, edits, imports, downloads and exports the comments of the danmaku objects of the scene open in the Beutl editor.";

    public override IReadOnlyList<McpToolDefinition> Tools => s_tools;

    public override async ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        try
        {
            return call.Name switch
            {
                ListObjectsTool => ListObjects(call),
                ReadCommentsTool => ReadComments(call),
                EditCommentsTool => await EditCommentsAsync(call, cancellationToken),
                ImportFileTool => await ImportFileAsync(call, cancellationToken),
                DownloadTool => await DownloadAsync(call, cancellationToken),
                ExportFileTool => await ExportFileAsync(call, cancellationToken),
                _ => McpToolResult.Error($"Unknown tool '{call.Name}'."),
            };
        }
        catch (ToolException ex)
        {
            return McpToolResult.Error(ex.Message);
        }
    }

    private static McpToolResult ListObjects(McpToolCall call)
    {
        Scene scene = RequireScene(call);
        var objects = new JsonArray();
        foreach (DanmakuDrawable drawable in FindDrawables(scene))
        {
            Element? element = drawable.FindHierarchicalParent<Element>();
            DanmakuCommentList comments = drawable.Comments.Value;
            var item = new JsonObject
            {
                ["objectId"] = drawable.Id.Value.ToString(),
                ["elementId"] = element?.Id.Value.ToString(),
                ["elementName"] = element?.Name.Value,
                ["startSeconds"] = element == null ? null : Seconds(element.Start.Value.ToTimeSpan()),
                ["lengthSeconds"] = element == null ? null : Seconds(element.Length.Value.ToTimeSpan()),
                ["zIndex"] = element?.ZIndex.Value,
                ["timeOffsetSeconds"] = Seconds(drawable.TimeOffset.Value.ToTimeSpan()),
                ["commentCount"] = comments.Count,
            };
            if (comments.Count > 0)
            {
                item["firstCommentSeconds"] = Seconds(comments[0].Time);
                item["lastCommentSeconds"] = Seconds(comments[^1].Time);
            }

            if (drawable.TryGetOriginalDuration(out MediaTime duration))
                item["originalDurationSeconds"] = Seconds(duration.ToTimeSpan());
            objects.Add(item);
        }

        return Json(new JsonObject { ["sceneId"] = scene.Id.Value.ToString(), ["objects"] = objects });
    }

    private static McpToolResult ReadComments(McpToolCall call)
    {
        JsonElement args = call.Arguments;
        DanmakuDrawable drawable = RequireTarget(RequireScene(call), OptionalString(args, "id"));
        string? query = OptionalString(args, "query");
        TimeSpan? start = OptionalSeconds(args, "startSeconds", allowNegative: true);
        TimeSpan? end = OptionalSeconds(args, "endSeconds", allowNegative: true);
        int offset = OptionalInt(args, "offset", 0, int.MaxValue) ?? 0;
        int limit = OptionalInt(args, "limit", 1, MaxLimit) ?? DefaultLimit;

        DanmakuCommentList list = drawable.Comments.Value;
        var matching = new List<int>();
        for (int i = 0; i < list.Count; i++)
        {
            DanmakuComment comment = list[i];
            if ((start == null || comment.Time >= start) && (end == null || comment.Time < end)
                && (string.IsNullOrEmpty(query) || comment.Text.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                matching.Add(i);
            }
        }

        var comments = new JsonArray();
        foreach (int index in matching.Skip(offset).Take(limit))
            comments.Add(Describe(index, list[index]));

        var result = new JsonObject
        {
            ["objectId"] = drawable.Id.Value.ToString(),
            ["totalCount"] = list.Count,
            ["matchedCount"] = matching.Count,
            ["offset"] = offset,
            ["comments"] = comments,
        };
        if ((long)offset + limit < matching.Count)
            result["nextOffset"] = offset + limit;
        return Json(result);
    }

    private static Task<McpToolResult> EditCommentsAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        JsonElement args = call.Arguments;
        string? id = OptionalString(args, "id");
        bool clear = OptionalBool(args, "clear") ?? false;
        int[] removed = OptionalArray(args, "remove").Select(e => ReadIndex(e, "remove")).ToArray();
        JsonElement[] updates = OptionalArray(args, "update").ToArray();
        DanmakuComment[] added = OptionalArray(args, "add").Select(ParseNewComment).ToArray();

        if (clear && (removed.Length > 0 || updates.Length > 0))
            throw new ToolException("clear cannot be combined with remove or update: clear already removes every comment.");
        if (!clear && removed.Length == 0 && updates.Length == 0 && added.Length == 0)
            throw new ToolException("Nothing to edit: pass clear, remove, update or add.");

        return EditAsync(call, cancellationToken, (scene, history) =>
        {
            DanmakuDrawable drawable = RequireTarget(scene, id);
            DanmakuCommentList current = drawable.Comments.Value;
            List<DanmakuComment> items = clear ? [] : [.. current.Items];
            var touched = new HashSet<int>();
            foreach (int index in removed)
                CheckIndex(index, current.Count, touched, "remove");

            foreach (JsonElement update in updates)
            {
                int index = ReadIndex(RequireProperty(update, "index", "update"), "update");
                CheckIndex(index, current.Count, touched, "update");
                items[index] = ApplyUpdate(current[index], update);
            }

            // Removed comments are dropped last, so the update indices still match the list that was read.
            var removedSet = removed.ToHashSet();
            DanmakuCommentList next = new(items.Where((_, i) => !removedSet.Contains(i)).Concat(added));
            if (!next.Equals(current))
            {
                drawable.Comments.Value = next;
                history.Commit(Strings.EditComment);
            }

            var addedIndices = new JsonArray();
            foreach (DanmakuComment comment in added)
            {
                int index = IndexOf(next, comment);
                if (index >= 0)
                    addedIndices.Add(index);
            }

            return Json(new JsonObject
            {
                ["objectId"] = drawable.Id.Value.ToString(),
                ["commentCount"] = next.Count,
                ["removed"] = clear ? current.Count : removed.Length,
                ["updated"] = updates.Length,
                ["added"] = added.Length,
                ["addedIndices"] = addedIndices,
            });
        });
    }

    private static async Task<McpToolResult> ImportFileAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        JsonElement args = call.Arguments;
        string? id = OptionalString(args, "id");
        string path = RequirePath(args);
        bool replace = ReadMode(args);
        // Find the target before reading, so a wrong id fails without touching the file.
        Guid objectId = RequireTarget(RequireScene(call), id).Id.Value;

        if (!File.Exists(path))
            throw new ToolException($"The file '{path}' does not exist.");

        List<DanmakuComment> comments;
        try
        {
            comments = await Task.Run(() => CommentFile.Read(path), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or JsonException)
        {
            throw new ToolException($"Could not read '{path}': {ex.Message}");
        }

        if (comments.Count == 0)
            throw new ToolException($"No comments were found in '{path}'.");

        return await ApplyImportedAsync(call, objectId, comments, replace, Strings.ImportCommentsHistory, cancellationToken);
    }

    private async Task<McpToolResult> DownloadAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        JsonElement args = call.Arguments;
        string? id = OptionalString(args, "id");
        string url = OptionalString(args, "url")?.Trim() ?? throw new ToolException("url is required.");
        bool replace = ReadMode(args);
        if (CommentSourceDetector.Detect(url) == null)
        {
            throw new ToolException(
                $"'{url}' is not a supported URL. Use a niconico video, a YouTube live stream or premiere, or a Twitch VOD URL.");
        }

        Guid objectId = RequireTarget(RequireScene(call), id).Id.Value;
        List<DanmakuComment> comments;
        try
        {
            comments = await _download(url, cancellationToken);
        }
        catch (CommentDownloadException ex)
        {
            throw new ToolException(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.ComponentModel.Win32Exception)
        {
            throw new ToolException($"The download failed: {ex.Message}");
        }

        if (comments.Count == 0)
            throw new ToolException("The video has no comments to download.");

        return await ApplyImportedAsync(call, objectId, comments, replace, Strings.DownloadComments, cancellationToken);
    }

    private static async Task<McpToolResult> ExportFileAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        JsonElement args = call.Arguments;
        DanmakuDrawable drawable = RequireTarget(RequireScene(call), OptionalString(args, "id"));
        string path = RequirePath(args);
        bool overwrite = OptionalBool(args, "overwrite") ?? false;
        if (!overwrite && File.Exists(path))
            throw new ToolException($"'{path}' already exists. Pass overwrite: true to replace it.");

        // The list is immutable, so it can be written off the UI thread.
        DanmakuCommentList comments = drawable.Comments.Value;
        string objectId = drawable.Id.Value.ToString();
        try
        {
            await Task.Run(() => CommentFile.Write(path, comments.Items, overwrite), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"Could not write '{path}': {ex.Message}");
        }

        return Json(new JsonObject { ["objectId"] = objectId, ["path"] = path, ["commentCount"] = comments.Count });
    }

    // The editor may have changed while the file was read or the download ran, so the object is found again by id.
    private static Task<McpToolResult> ApplyImportedAsync(
        McpToolCall call, Guid objectId, List<DanmakuComment> comments, bool replace, string historyName,
        CancellationToken cancellationToken)
    {
        return EditAsync(call, cancellationToken, (scene, history) =>
        {
            DanmakuDrawable drawable = FindDrawables(scene).FirstOrDefault(d => d.Id.Value == objectId)
                                       ?? throw new ToolException("The danmaku object was removed before the comments arrived.");
            DanmakuCommentList current = drawable.Comments.Value;
            DanmakuCommentList next = replace ? new DanmakuCommentList(comments) : current.AddRange(comments);
            if (!next.Equals(current))
            {
                drawable.Comments.Value = next;
                history.Commit(historyName);
            }

            return Json(new JsonObject
            {
                ["objectId"] = objectId.ToString(),
                ["mode"] = replace ? "replace" : "append",
                ["imported"] = comments.Count,
                ["commentCount"] = next.Count,
            });
        });
    }

    /// <summary>
    /// Runs an edit once the user has finished any gesture in progress, so it gets its own undo entry instead of
    /// joining theirs.
    /// </summary>
    private static Task<McpToolResult> EditAsync(
        McpToolCall call, CancellationToken cancellationToken, Func<Scene, HistoryManager, McpToolResult> edit)
    {
        // The MCP server that runs without the editor has no UI thread to ask about, so this is checked first.
        if (call.EditorContext == null)
            throw NoEditor();

        return EditInEditorAsync(call, cancellationToken, edit);
    }

    private static async Task<McpToolResult> EditInEditorAsync(
        McpToolCall call, CancellationToken cancellationToken, Func<Scene, HistoryManager, McpToolResult> edit)
    {
        // The history must be used on the UI thread, where the call starts but an await may not return.
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => EditInEditorAsync(call, cancellationToken, edit));

        if (call.EditorContext?.GetService(typeof(HistoryManager)) is not HistoryManager history)
            throw NoEditor();

        McpToolResult? result = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(s_editSessionWait);
        try
        {
            // The editor resolves its services again here, because the edit may wait for the user.
            await history.RunAfterEditAsync(() => result = edit(RequireScene(call), history), deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ToolException("The user is still editing in Beutl. Try again once they have finished.");
        }
        catch (ObjectDisposedException)
        {
            throw NoEditor();
        }

        return result ?? throw NoEditor();
    }

    private static Scene RequireScene(McpToolCall call)
    {
        return call.EditorContext?.GetService(typeof(Scene)) as Scene ?? throw NoEditor();
    }

    private static ToolException NoEditor() => new(
        "Open a scene in the Beutl editor first, and call this tool through that editor (pass its instanceId): "
        + "the MCP server that runs without the editor has no scene.");

    internal static IEnumerable<DanmakuDrawable> FindDrawables(IHierarchical node)
    {
        foreach (IHierarchical child in node.HierarchicalChildren)
        {
            if (child is DanmakuDrawable drawable)
                yield return drawable;

            foreach (DanmakuDrawable nested in FindDrawables(child))
                yield return nested;
        }
    }

    private static DanmakuDrawable RequireTarget(Scene scene, string? id)
    {
        DanmakuDrawable[] all = FindDrawables(scene).ToArray();
        if (id == null)
        {
            return all.Length switch
            {
                1 => all[0],
                0 => throw new ToolException(
                    "The scene has no danmaku object. Add one from the library (Danmaku) to the timeline first."),
                _ => throw new ToolException(
                    $"The scene has {all.Length} danmaku objects. Pass the id of one, from {ListObjectsTool}."),
            };
        }

        if (!Guid.TryParse(id, out Guid guid))
            throw new ToolException($"'{id}' is not an id. Use an objectId or elementId from {ListObjectsTool}.");

        if (all.FirstOrDefault(d => d.Id.Value == guid) is { } byObject)
            return byObject;

        DanmakuDrawable[] inElement = all.Where(d => d.FindHierarchicalParent<Element>()?.Id.Value == guid).ToArray();
        return inElement.Length switch
        {
            1 => inElement[0],
            0 => throw new ToolException($"No danmaku object has the id '{id}'. Call {ListObjectsTool} for the ids."),
            _ => throw new ToolException($"The element '{id}' holds {inElement.Length} danmaku objects. Pass an objectId instead."),
        };
    }

    private static JsonObject Describe(int index, DanmakuComment comment)
    {
        return new JsonObject
        {
            ["index"] = index,
            ["timeSeconds"] = Seconds(comment.Time),
            ["text"] = comment.Text,
            ["position"] = comment.Position switch
            {
                CommentPosition.Top => "top",
                CommentPosition.Bottom => "bottom",
                _ => "scroll",
            },
            ["size"] = comment.Size switch
            {
                CommentSize.Big => "big",
                CommentSize.Small => "small",
                _ => "medium",
            },
            ["color"] = comment.Color is { } color ? CommentCommands.FormatColor(color) : null,
        };
    }

    private static DanmakuComment ParseNewComment(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new ToolException("Each item of add must be an object.");

        TimeSpan time = OptionalSeconds(item, "timeSeconds", allowNegative: false)
                        ?? throw new ToolException("Each item of add needs timeSeconds.");
        string text = ReadText(item) ?? throw new ToolException("Each item of add needs text.");
        return new DanmakuComment(time, text, ReadPosition(item) ?? CommentPosition.Scroll, ReadSize(item) ?? CommentSize.Medium,
            ReadColor(item, out Media.Color? color) ? color : null);
    }

    private static DanmakuComment ApplyUpdate(DanmakuComment comment, JsonElement update)
    {
        return comment with
        {
            Time = OptionalSeconds(update, "timeSeconds", allowNegative: false) ?? comment.Time,
            Text = ReadText(update) ?? comment.Text,
            Position = ReadPosition(update) ?? comment.Position,
            Size = ReadSize(update) ?? comment.Size,
            Color = ReadColor(update, out Media.Color? color) ? color : comment.Color,
        };
    }

    private static string? ReadText(JsonElement item)
    {
        string? text = OptionalString(item, "text");
        if (text == null)
            return null;

        text = text.Replace("\r\n", "\n");
        return string.IsNullOrWhiteSpace(text) ? throw new ToolException("A comment's text cannot be empty.") : text;
    }

    private static CommentPosition? ReadPosition(JsonElement item)
    {
        return OptionalString(item, "position")?.ToLowerInvariant() switch
        {
            null => null,
            "scroll" => CommentPosition.Scroll,
            "top" => CommentPosition.Top,
            "bottom" => CommentPosition.Bottom,
            var other => throw new ToolException($"'{other}' is not a position. Use scroll, top or bottom."),
        };
    }

    private static CommentSize? ReadSize(JsonElement item)
    {
        return OptionalString(item, "size")?.ToLowerInvariant() switch
        {
            null => null,
            "medium" => CommentSize.Medium,
            "big" => CommentSize.Big,
            "small" => CommentSize.Small,
            var other => throw new ToolException($"'{other}' is not a size. Use medium, big or small."),
        };
    }

    // Returns whether the item sets the colour; null resets it to the default white.
    private static bool ReadColor(JsonElement item, out Media.Color? color)
    {
        color = null;
        if (!item.TryGetProperty("color", out JsonElement value))
            return false;
        if (value.ValueKind == JsonValueKind.Null)
            return true;
        if (value.ValueKind != JsonValueKind.String)
            throw new ToolException("color must be a string or null.");

        string text = value.GetString()!;
        if (!CommentCommands.TryParseColor(text, out Media.Color parsed))
            throw new ToolException($"'{text}' is not a colour. Use a colour name such as red, or #RRGGBB.");

        color = parsed;
        return true;
    }

    private static void CheckIndex(int index, int count, HashSet<int> touched, string name)
    {
        if (index >= count)
        {
            throw new ToolException(
                $"{name} index {index} is out of range: the object has {count} comments. Read the comments again.");
        }

        if (!touched.Add(index))
            throw new ToolException($"Comment {index} is listed more than once in remove and update.");
    }

    private static int ReadIndex(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int index) || index < 0)
            throw new ToolException($"{name} needs comment indices: integers of 0 or more.");
        return index;
    }

    private static int IndexOf(DanmakuCommentList list, DanmakuComment comment)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], comment))
                return i;
        }

        return -1;
    }

    private static bool ReadMode(JsonElement args)
    {
        return OptionalString(args, "mode")?.ToLowerInvariant() switch
        {
            null or "replace" => true,
            "append" => false,
            var other => throw new ToolException($"'{other}' is not a mode. Use replace or append."),
        };
    }

    private static string RequirePath(JsonElement args)
    {
        string path = OptionalString(args, "path") ?? throw new ToolException("path is required.");
        if (!Path.IsPathFullyQualified(path))
            throw new ToolException($"'{path}' is not an absolute path.");
        return path;
    }

    private static JsonElement RequireProperty(JsonElement item, string name, string owner)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out JsonElement value))
            throw new ToolException($"Each item of {owner} needs {name}.");
        return value;
    }

    private static string? OptionalString(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ToolException($"{name} must be a string.");
    }

    private static bool? OptionalBool(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ToolException($"{name} must be true or false."),
        };
    }

    private static int? OptionalInt(JsonElement args, string name, int min, int max)
    {
        if (!args.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) || number < min || number > max)
            throw new ToolException($"{name} must be an integer from {min} to {max}.");
        return number;
    }

    private static TimeSpan? OptionalSeconds(JsonElement args, string name, bool allowNegative)
    {
        if (!args.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return null;
        // TimeSpan holds about 29,000 years; a day is far more than any video.
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double seconds)
            || !double.IsFinite(seconds) || Math.Abs(seconds) > TimeSpan.FromDays(1).TotalSeconds
            || (!allowNegative && seconds < 0))
        {
            throw new ToolException(allowNegative ? $"{name} must be a number of seconds." : $"{name} must be a number of seconds, 0 or more.");
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static IEnumerable<JsonElement> OptionalArray(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return [];
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : throw new ToolException($"{name} must be an array.");
    }

    private static double Seconds(TimeSpan time) => Math.Round(time.TotalSeconds, 3);

    private static McpToolResult Json(JsonObject value) => McpToolResult.Json(JsonSerializer.SerializeToElement(value));

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>A problem the agent can fix, reported as an MCP tool error.</summary>
    private sealed class ToolException(string message) : Exception(message);
}
