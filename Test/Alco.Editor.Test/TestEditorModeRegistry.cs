using Alco.Editor.Extensibility;
using NUnit.Framework;

namespace Alco.Editor.Test;

/// <summary>Tests registration and lookup invariants of <see cref="EditorModeRegistry"/> without an engine or GUI context.</summary>
[TestFixture]
public sealed class TestEditorModeRegistry
{
    /// <summary>Modes preserve registration order and resolve by exact ID.</summary>
    [Test]
    public void RegisterAndTryGet_PreservesOrderAndResolvesIds()
    {
        var registry = new EditorModeRegistry();
        var first = new FakeEditorMode("mode.first", "First");
        var second = new FakeEditorMode("mode.second", "Second");

        registry.Register(first);
        registry.Register(second);

        Assert.Multiple(() =>
        {
            Assert.That(registry.Modes, Is.EqualTo(new IEditorMode[] { first, second }));
            Assert.That(registry.TryGet("mode.first", out IEditorMode? foundFirst), Is.True);
            Assert.That(foundFirst, Is.SameAs(first));
            Assert.That(registry.TryGet("mode.second", out IEditorMode? foundSecond), Is.True);
            Assert.That(foundSecond, Is.SameAs(second));
            Assert.That(registry.TryGet("mode.missing", out IEditorMode? missing), Is.False);
            Assert.That(missing, Is.Null);
            Assert.That(registry.TryGet(string.Empty, out _), Is.False);
        });
    }

    /// <summary>Registering a duplicate mode ID fails without mutating the registry.</summary>
    [Test]
    public void Register_DuplicateIdThrowsWithoutMutating()
    {
        var registry = new EditorModeRegistry();
        var original = new FakeEditorMode("mode.dup", "Original");
        registry.Register(original);

        Assert.Throws<ArgumentException>(() => registry.Register(new FakeEditorMode("mode.dup", "Duplicate")));
        Assert.That(registry.Modes, Is.EqualTo(new IEditorMode[] { original }));
    }

    /// <summary>Null modes or blank mode IDs are rejected without mutating the registry.</summary>
    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \t")]
    public void Register_InvalidIdThrows(string? id)
    {
        var registry = new EditorModeRegistry();

        Assert.Throws<ArgumentNullException>(() => registry.Register(null!));
        Assert.That(() => registry.Register(new FakeEditorMode(id!, "Title")), Throws.InstanceOf<ArgumentException>());
        Assert.That(registry.Modes, Is.Empty);
    }

    private sealed class FakeEditorMode(string id, string title) : IEditorMode
    {
        public string Id { get; } = id;
        public string Title { get; } = title;
        public string Description => "Fake mode";

        public void Draw(EditorContext context, float delta)
        {
        }
    }
}
