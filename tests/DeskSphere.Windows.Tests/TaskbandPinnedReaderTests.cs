using System;
using System.Collections.Generic;
using System.Text;
using DeskSphere.Windows;
using Xunit;

namespace DeskSphere.Windows.Tests;

/// <summary>
/// Parseur du blob Taskband : les épinglages AUMID (UWP/Store) n'ont pas de .lnk,
/// ils doivent être restitués (AppID) pour apparaître dans la liste des épinglages.
/// </summary>
public sealed class TaskbandPinnedReaderTests
{
    /// <summary>Construit un SHITEMID [header 8 o][bloc BEEFxxxx][mot d'offset final], comme InjectBeef001D du script.</summary>
    private static byte[] ItemWithBlock(uint signature, string? appId)
    {
        byte[] nameBytes = appId is null ? Array.Empty<byte>() : Encoding.Unicode.GetBytes(appId + "\0");
        int blockCb = 12 + nameBytes.Length;
        int total = 8 + blockCb;
        var item = new byte[total];
        Array.Copy(Encoding.ASCII.GetBytes("ABCD1234"), item, 8); // header quelconque
        BitConverter.TryWriteBytes(item.AsSpan(8), (ushort)blockCb);
        BitConverter.TryWriteBytes(item.AsSpan(12), signature); // signature à +4 du bloc
        BitConverter.TryWriteBytes(item.AsSpan(16), (ushort)2);   // type
        Array.Copy(nameBytes, 0, item, 18, nameBytes.Length);
        BitConverter.TryWriteBytes(item.AsSpan(total - 2), (ushort)8); // offset du premier bloc (écrase le \0 final)
        BitConverter.TryWriteBytes(item.AsSpan(0), (ushort)total);
        return item;
    }

    private static byte[] Blob(params byte[][] items)
    {
        var bytes = new List<byte>();
        foreach (byte[] item in items)
        {
            var pidl = new List<byte>(item) { 0, 0 }; // terminateur PIDL
            bytes.Add(0); // CSIDL racine
            bytes.AddRange(BitConverter.GetBytes((uint)pidl.Count));
            bytes.AddRange(pidl);
        }
        bytes.Add(0xFF);
        return bytes.ToArray();
    }

    [Fact]
    public void ParseFavoritesBlob_ExtractsAppIdFromBeef001D()
    {
        byte[] blob = Blob(ItemWithBlock(0xBEEF001D, "Microsoft.WindowsStore_8wekyb3d8bbwe!App"));

        var entries = TaskbandPinnedReader.ParseFavoritesBlob(blob);

        var entry = Assert.Single(entries);
        Assert.Equal("Microsoft.WindowsStore_8wekyb3d8bbwe!App", entry.AppId);
        Assert.False(entry.Retired);
    }

    [Fact]
    public void ParseFavoritesBlob_DetectsRetiredBeef002C()
    {
        byte[] blob = Blob(ItemWithBlock(0xBEEF002C, null));

        var entry = Assert.Single(TaskbandPinnedReader.ParseFavoritesBlob(blob));

        Assert.True(entry.Retired);
    }

    [Fact]
    public void ParseFavoritesBlob_Truncated_ReturnsEmptyWithoutThrowing()
    {
        byte[] blob = { 0, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 }; // taille PIDL énorme, blob tronqué

        var entries = TaskbandPinnedReader.ParseFavoritesBlob(blob);

        Assert.Empty(entries);
    }
}
