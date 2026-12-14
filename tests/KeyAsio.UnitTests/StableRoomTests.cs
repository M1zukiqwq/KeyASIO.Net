using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Sync.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace KeyAsio.UnitTests;

public sealed class StableRoomTests
{
    private readonly MemoryScan _scan = new(NullLogger<MemoryScan>.Instance);

    private void Publish(OsuMemoryStatus status, string folder, string file = "map.osu")
    {
        _scan.PublishBeatmapAndStatus(new OsuMemoryData
        {
            RawStatus = (int)status, FolderName = folder, OsuFileName = file
        }, "Songs");
    }

    [Fact]
    public void Rejoin_SameFilenameInDifferentFolder_StartsWithTheNewPath()
    {
        var memory = _scan.MemoryReadObject;
        var starts = new List<string?>();
        var changesDuringPlay = 0;
        memory.OsuStatusChanged += (_, status) =>
        {
            if (status == OsuMemoryStatus.Playing) starts.Add(memory.BeatmapIdentifier.FilenameFull);
        };
        memory.BeatmapIdentifierChanged += (_, _) =>
        {
            if (memory.OsuStatus == OsuMemoryStatus.Playing) changesDuringPlay++;
        };

        Publish(OsuMemoryStatus.MultiRoom, "first");
        Publish(OsuMemoryStatus.Playing, "first");
        Publish(OsuMemoryStatus.MultiRoom, "preview");
        Publish(OsuMemoryStatus.MultiLobby, "");
        Publish(OsuMemoryStatus.MultiRoom, "preview");
        Publish(OsuMemoryStatus.Playing, "second");
        Publish(OsuMemoryStatus.Playing, "second");

        Assert.Equal([Path.Combine("Songs", "first", "map.osu"), Path.Combine("Songs", "second", "map.osu")], starts);
        Assert.Equal(0, changesDuringPlay);
    }

    [Theory]
    [InlineData("", "new.osu")]
    [InlineData("new", "")]
    [InlineData("  ", "new.osu")]
    public void IncompleteScan_WaitsAtStartButKeepsAnActiveBeatmap(string folder, string file)
    {
        var memory = _scan.MemoryReadObject;
        Publish(OsuMemoryStatus.MultiRoom, "old");
        Publish(OsuMemoryStatus.Playing, folder, file);
        Assert.Equal(OsuMemoryStatus.Playing, memory.OsuStatus);
        Assert.Equal(default, memory.BeatmapIdentifier);

        Publish(OsuMemoryStatus.Playing, "new", "new.osu");
        var expected = new BeatmapIdentifier(Path.Combine("Songs", "new"), "new.osu");
        Assert.Equal(expected, memory.BeatmapIdentifier);
        Publish(OsuMemoryStatus.Playing, folder, file);
        Assert.Equal(expected, memory.BeatmapIdentifier);
    }
}
