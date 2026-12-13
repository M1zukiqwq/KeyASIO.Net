namespace KeyAsio.Application.Models;

public sealed record LazerSkinFile(string Name, string Path);

public sealed record LazerSkinInfo(string Id, string Name, string? Creator, LazerSkinFile[] Files);
