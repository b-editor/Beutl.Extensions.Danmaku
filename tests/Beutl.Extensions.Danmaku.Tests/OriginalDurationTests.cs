using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Extensions.Danmaku.Comments;
using Beutl.Extensions.Danmaku.Graphics;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Extensions.Danmaku.Tests;

// The timeline's "元の長さに変更" and the clamp-to-original-length setting read these values from the element's
// objects through IOriginalDurationProvider.
public class OriginalDurationTests
{
    private static readonly DecoderRegistry s_decoders = new(new ExtensionConfig());

    private static DanmakuCommentList Comments(string content) => new(CommentParser.Parse(content));

    private static bool TryGetOriginalDuration(Element element, out MediaTime duration)
    {
        foreach (IOriginalDurationProvider provider in element.Objects.OfType<IOriginalDurationProvider>())
        {
            if (provider.HasOriginalDuration() && provider.TryGetOriginalDuration(out duration, s_decoders))
                return true;
        }

        duration = default;
        return false;
    }

    [Test]
    public void LastsUntilTheLastCommentLeaves()
    {
        var drawable = new DanmakuDrawable();
        // A scrolling comment at 1 s leaves at 1 + 4 * 3/4 = 4 s; a fixed one at 2 s leaves at 5 s.
        drawable.Comments.Value = Comments("1.0\t\t流れる\n2.0\tue\t固定");
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(drawable);

        Assert.That(TryGetOriginalDuration(element, out MediaTime duration), Is.True);
        Assert.That(duration, Is.EqualTo(MediaTime.FromSeconds(5)));

        drawable.TimeOffset.Value = MediaTime.FromSeconds(1);
        drawable.ScrollDuration.Value = 8f;
        Assert.That(TryGetOriginalDuration(element, out duration), Is.True);
        // The scrolling comment now leaves at 1 + 8 * 3/4 = 7 s, plus the 1 s offset.
        Assert.That(duration, Is.EqualTo(MediaTime.FromSeconds(8)));
    }

    [Test]
    public void HasNoOriginalDurationWithoutComments()
    {
        var drawable = new DanmakuDrawable();
        Assert.That(drawable.HasOriginalDuration(), Is.False);
        Assert.That(drawable.TryGetOriginalDuration(out _), Is.False);

        drawable.Comments.Value = Comments("1.0\t\tある");
        Assert.That(drawable.HasOriginalDuration(), Is.True);

        drawable.Comments.Value = Comments("# no comments");
        Assert.That(drawable.HasOriginalDuration(), Is.False);
    }
}
