using System.Text;
using Sic.Core.Bridges;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The briefs' folders on a Linux host once a sub-agent has written in its pane's, on folders kept in memory with links and modes.</summary>
public sealed class LinuxTaskFilesTests
{
    private static readonly string Pane = new('a', 32), Other = new('b', 32);
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private sealed class Node
    {
        public SortedDictionary<string, Node>? Children;
        public Node? Link;
        /// <summary>Where a link of SicTerm's says it leads.</summary>
        public string? Target;
        /// <summary>Whether its owner may enter it, and whether others may.</summary>
        public bool Locked, Open;
        public string Text = "";
        public DateTimeOffset Written = Now;

        public static Node Folder(params (string Name, Node Node)[] children) => new() { Children = new(children.ToDictionary(child => child.Name, child => child.Node), StringComparer.Ordinal) };
        public Node this[string path] => path.Split('/').Aggregate(this, (node, name) => node.Children![name]);
        public bool Has(string path) => path.Split('/').Aggregate((Node?)this, (node, name) => node?.Children?.GetValueOrDefault(name)) is not null;
    }

    /// <summary>What was opened and how many were at once.</summary>
    private sealed class Opened { public int Now, Most; public readonly HashSet<Node> Nodes = []; public Node? Stuck; }

    private sealed class Folder : IPrivateFolder
    {
        private readonly Node _node;
        private readonly Opened _opened;
        private bool _closed;

        public Folder(Node node, Opened opened)
        {
            (_node, _opened) = (node, opened);
            _opened.Nodes.Add(node);
            _opened.Most = Math.Max(_opened.Most, ++_opened.Now);
        }

        private Node Child(string name, bool create)
        {
            if (create && !_node.Children!.ContainsKey(name)) _node.Children[name] = Node.Folder();
            return _node.Children!.GetValueOrDefault(name) is { Children: not null } child ? child : throw new IOException(name + " is not there, or is a link or a file.");
        }

        public IPrivateFolder Open(string name, bool create) => Child(name, create) is { Locked: false, Open: false } child ? new Folder(child, _opened) : throw new IOException(name + " is open to other users.");

        public IPrivateFolder Enter(string name, bool create)
        {
            var child = Child(name, create);
            child.Locked = false;
            return new Folder(child, _opened);
        }

        public void Create(string name, ReadOnlySpan<byte> content) { if (!_node.Children!.TryAdd(name, new() { Text = Encoding.UTF8.GetString(content) })) throw new IOException(name + " is there."); }
        public void Keep(string name, ReadOnlySpan<byte> content) => throw new NotSupportedException();
        public IReadOnlyList<PrivateEntry> List() => [.. _node.Children!.Select(child => new PrivateEntry(child.Key, child.Value.Written, child.Value.Children is not null, child.Value.Link is not null || child.Value.Target is not null))];
        public void Link(string name, string target)
        {
            if (_node.Children!.GetValueOrDefault(name) is { Children.Count: > 0 }) throw new IOException(name + " is a folder with something in it.");
            if (_node.Children!.GetValueOrDefault(name)?.Target != target) _node.Children![name] = new() { Target = target };
        }
        public void Remove(string name) { if (_node.Children!.GetValueOrDefault(name) is { Children: not null }) throw new IOException(name + " is a folder."); _node.Children!.Remove(name); }
        public void RemoveFolder(string name) { if (_node.Children!.GetValueOrDefault(name) is { Children.Count: 0 } child && child != _opened.Stuck) _node.Children!.Remove(name); }
        public void MoveTo(IPrivateFolder to, string name, string newName)
        {
            if (_node.Children![name] is { Locked: true }) throw new IOException(name + " cannot be moved.");
            ((Folder)to)._node.Children!.Add(newName, _node.Children[name]);
            _node.Children.Remove(name);
        }
        public void Dispose() { if (!_closed) _opened.Now--; _closed = true; }
    }

    private readonly Node _briefs = Node.Folder();
    private readonly Opened _opened = new();
    private readonly Node _links = Node.Folder();
    private IPrivateFolder Root => new Folder(_briefs, new());
    private IPrivateFolder Links => new Folder(_links, new());

    private void Write(string pane, string name = "reviewer-m4n5pq.md", DateTimeOffset? written = null)
    {
        Assert.Equal("briefs/" + pane + "/in/" + name, LinuxTaskFiles.Write(Root, new(pane, name, "Review.")));
        foreach (var file in _briefs[pane + "/in"].Children!.Values) file.Written = written ?? Now;
    }

    [Fact]
    public void ABrief_IsBesideNothingOfSicTerms_AndAFollowUpFindsItsFolderWhateverBecameOfThePanes()
    {
        Write(Pane);
        Assert.Equal(["in"], _briefs[Pane].Children!.Keys);
        Assert.Equal([TaskFiles.Marker, "reviewer-m4n5pq.md"], _briefs[Pane + "/in"].Children!.Keys);
        (_briefs[Pane].Locked, _briefs[Pane].Open) = (true, true);
        Write(Pane, "reviewer-followup-h22jrc.md");
        Assert.True(LinuxTaskFiles.Has(Root, Pane, "reviewer-followup-h22jrc.md"));
        Assert.False(LinuxTaskFiles.Has(Root, Pane, "reviewer-other.md"));
        // The folder of the briefs themselves is held to be SicTerm's alone.
        _briefs[Pane + "/in"].Open = true;
        Assert.Throws<IOException>(() => LinuxTaskFiles.Write(Root, new(Pane, "reviewer-x.md", "Review.")));
    }

    [Fact]
    public void WhateverASubAgentLeft_GoesWithItsBriefs_AndNoLinkIsFollowed()
    {
        var home = Node.Folder(("secret", new() { Text = "The user's own." }), ("folder", Node.Folder(("more", new()))));
        Write(Pane);
        var pane = _briefs[Pane].Children!;
        pane["link"] = new() { Link = home };
        pane["file.md"] = new();
        // A mark and a brief of its own making count for nothing.
        pane[TaskFiles.Marker] = new();
        pane["empty"] = Node.Folder();
        pane["locked"] = Node.Folder(("in", Node.Folder(("x.md", new()), ("up", new() { Link = home }))), ("locked", Node.Folder(("x", new()))), ("same", new()));
        pane["locked"].Locked = pane["locked"]["locked"].Locked = true;
        pane["wide"] = Node.Folder([.. Enumerable.Range(0, 300).Select(i => ("f" + i, i % 2 == 0 ? new Node() : Node.Folder(("x", new()))))]);
        var deep = Node.Folder(("last", new() { Link = home }));
        for (var i = 0; i < 2000; i++) deep = Node.Folder(("d", deep), ("f", new()));
        pane["deep"] = deep;
        var nodes = home.Children!.Values.Append(home).ToArray();

        LinuxTaskFiles.Drop(new Folder(_briefs, _opened), Links, Pane);
        Assert.Empty(_briefs.Children!);
        Assert.Equal((2, 1), (home.Children!.Count, home["folder"].Children!.Count));
        Assert.DoesNotContain(nodes, _opened.Nodes.Contains);
        // The root, the pane's, its briefs', and two on the way down.
        Assert.InRange(_opened.Most, 3, 5);
        Assert.Equal(1, _opened.Now);
    }

    [Fact]
    public void WhatASubAgentLeft_StaysAsLongAsItsBriefs_AndSaysNothingOfTheirAge()
    {
        var old = Now - TaskFiles.Keep;
        Write(Pane, written: old.AddMinutes(1));
        Write(Other, written: old);
        _briefs[Pane].Children!["ancient"] = new() { Written = old.AddDays(-100) };
        _briefs[Other].Children!["future"] = new() { Written = Now.AddDays(100) };
        LinuxTaskFiles.Prune(Root, Links, new HashSet<string> { Other }, Now);
        Assert.True(_briefs.Has(Pane + "/ancient"));
        Assert.True(_briefs.Has(Other + "/in/reviewer-m4n5pq.md"));
        LinuxTaskFiles.Prune(Root, Links, None, Now);
        Assert.Equal([Pane], _briefs.Children!.Keys);
        LinuxTaskFiles.Prune(Root, Links, None, Now.AddMinutes(1));
        Assert.Empty(_briefs.Children!);
    }

    [Fact]
    public void WithoutSicTermsMarkAmongTheBriefs_OrWithMoreThanBriefsThere_NothingGoes()
    {
        Node Kept(params (string, Node)[] inside) => Node.Folder(("in", Node.Folder(inside)), ("beside", Node.Folder(("x", new()))));
        _briefs.Children![Pane] = Kept(("notes.md", new()));
        _briefs.Children[Other] = Kept((TaskFiles.Marker, new()), ("notes.txt", new()));
        // One a sub-agent marked itself, one whose briefs' folder is a link, and one with a mark and none.
        _briefs.Children[new('c', 32)] = Node.Folder((TaskFiles.Marker, new()), ("x.md", new()));
        _briefs.Children[new('d', 32)] = Node.Folder(("in", new() { Link = Node.Folder((TaskFiles.Marker, new())) }));
        _briefs.Children["notes"] = Kept((TaskFiles.Marker, new()));
        foreach (var name in _briefs.Children.Keys.ToArray()) LinuxTaskFiles.Drop(Root, Links, name);
        LinuxTaskFiles.Prune(Root, Links, None, Now.AddYears(1));
        Assert.Equal(5, _briefs.Children.Count);
        foreach (var path in new[] { Pane + "/in/notes.md", Pane + "/beside/x", Other + "/in/" + TaskFiles.Marker, Other + "/in/notes.txt", Other + "/beside/x", new string('c', 32) + "/x.md", new string('d', 32) + "/in", "notes/beside/x" })
            Assert.True(_briefs.Has(path), path);
    }

    [Fact]
    public void WhatCannotBeCleared_IsNotTriedForEver_AndTheFolderIsStillKnown()
    {
        Write(Pane);
        _briefs[Pane].Children!["stuck"] = _opened.Stuck = Node.Folder();
        LinuxTaskFiles.Drop(new Folder(_briefs, _opened), Links, Pane);
        Assert.Equal([TaskFiles.Marker], _briefs[Pane + "/in"].Children!.Keys);
        _opened.Stuck = null;
        LinuxTaskFiles.Drop(new Folder(_briefs, _opened), Links, Pane);
        Assert.Empty(_briefs.Children!);

        // Deeper than one clean-up goes: the next goes on from where it was.
        Write(Pane);
        var deep = Node.Folder();
        for (var i = 0; i < LinuxTaskFiles.MostRounds + 10; i++) deep = Node.Folder(("d", deep));
        _briefs[Pane].Children!["deep"] = deep;
        LinuxTaskFiles.Drop(Root, Links, Pane);
        Assert.True(_briefs.Has(Pane + "/in/" + TaskFiles.Marker));
        LinuxTaskFiles.Drop(Root, Links, Pane);
        Assert.Empty(_briefs.Children!);
    }

    private void WriteLinked(string pane, string name = "reviewer-m4n5pq.md") => Assert.Equal("tasks/" + pane + "/" + name, LinuxTaskFiles.Write(Root, new(pane, name, "Review.", Linked: true), Links));

    [Fact]
    public void ALink_IsMadeWithItsBrief_AndPutRightWithTheNext()
    {
        WriteLinked(Pane);
        var made = _links[Pane];
        Assert.Equal("../briefs/" + Pane + "/in", made.Target);
        Assert.Equal("Review.", _briefs[Pane + "/in/reviewer-m4n5pq.md"].Text);
        WriteLinked(Pane, "reviewer-a.md");
        Assert.Same(made, _links[Pane]);
        var elsewhere = Node.Folder(("x", new()));
        foreach (var other in new Node[] { new() { Target = "../briefs/" + Other + "/in" }, new() { Link = elsewhere }, new() { Text = "x" }, Node.Folder() })
        {
            _links.Children![Pane] = other;
            WriteLinked(Pane, "reviewer-b" + _briefs[Pane + "/in"].Children!.Count + ".md");
            Assert.Equal("../briefs/" + Pane + "/in", _links[Pane].Target);
        }
        Assert.Single(elsewhere.Children!);
        // Nothing is thrown away for it, and a brief that could not be found by its link is not written.
        _links.Children![Pane] = elsewhere;
        Assert.Throws<IOException>(() => WriteLinked(Pane, "reviewer-c.md"));
        Assert.False(_briefs.Has(Pane + "/in/reviewer-c.md"));
    }

    [Fact]
    public void ALink_GoesWithItsBriefs_AndSoDoesOneThatLeadsToNone()
    {
        var third = new string('c', 32);
        foreach (var pane in new[] { Pane, Other, third }) WriteLinked(pane);
        foreach (var file in _briefs[Pane + "/in"].Children!.Values) file.Written = Now - TaskFiles.Keep;
        foreach (var file in _briefs[Other + "/in"].Children!.Values.Concat(_briefs[third + "/in"].Children!.Values)) file.Written = Now;
        LinuxTaskFiles.Drop(Root, Links, third);
        Assert.Equal([Pane, Other], _links.Children!.Keys);
        string Cut(char pane) => new string(pane, 32) + "." + new string('0', 32) + ".tmp";
        _links.Children![new('d', 32)] = new() { Target = "../briefs/" + new string('d', 32) + "/in" };
        _links.Children[Cut('e')] = new() { Target = "x", Written = Now - TaskFiles.Keep };
        _links.Children[Cut('f')] = new() { Target = "x", Written = Now };
        // What is no link, or has no name of SicTerm's, is not its to take.
        _links.Children[new('9', 32)] = new() { Text = "The user's own." };
        _links.Children["mine"] = new() { Link = _briefs, Written = Now.AddYears(-1) };
        // Nor is one that only begins as a link being made does.
        string[] near = [Pane + ".tmp", Pane + ".notes", Pane + "." + new string('0', 31) + ".tmp", Pane + "." + new string('A', 32) + ".tmp", Pane + "." + new string('0', 32) + ".tmp.old", Pane + "." + new string('0', 32), Cut('e') + ".tmp"];
        foreach (var name in near) _links.Children[name] = new() { Target = "x", Written = Now.AddYears(-1) };
        LinuxTaskFiles.Prune(Root, Links, None, Now);
        Assert.Equal(new[] { new string('9', 32), Other, Cut('f'), "mine" }.Concat(near).Order(StringComparer.Ordinal), _links.Children.Keys);
        // Briefs that stay keep their link, and a start that came to nothing before its brief leaves none.
        _briefs[Other].Children!["stuck"] = _opened.Stuck = Node.Folder();
        LinuxTaskFiles.Drop(new Folder(_briefs, _opened), Links, Other);
        Assert.True(_links.Has(Other));
        _briefs.Children!.Remove(Other);
        LinuxTaskFiles.Drop(Root, Links, Other);
        Assert.False(_links.Has(Other));
        // Without a folder of links the briefs go all the same.
        Write(Pane);
        LinuxTaskFiles.Drop(Root, null, Pane);
        Write(Pane, written: Now - TaskFiles.Keep);
        LinuxTaskFiles.Prune(Root, null, None, Now);
        Assert.Empty(_briefs.Children!);
    }

    [Theory]
    [InlineData("/s/briefs/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/in", "/s/briefs")]
    [InlineData("/s/briefs/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null)]
    [InlineData("/s/briefs/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/in/in", null)]
    [InlineData("/s/briefs/../in", null)]
    [InlineData("", null)]
    public void TheFolderOfAllBriefs_IsToldFromOnePanesAlone(string folder, string? root)
    {
        Assert.Equal(root, LinuxTaskFiles.RootOf(folder));
        if (root is not null) Assert.Equal(folder, LinuxTaskFiles.FolderOf(root, Pane));
    }
}
