using System.Runtime.ExceptionServices;
using DeskSphere.Windows;
using Xunit;
using Forms = System.Windows.Forms;

namespace DeskSphere.Windows.Tests;

public sealed class IconLayoutServiceTests
{
    [Fact]
    public void Snapshot_ReadsFullNamesWithSameFirstLetter() => RunSta(() =>
    {
        using var form = new Forms.Form();
        using var list = new Forms.ListView { View = Forms.View.LargeIcon };
        form.Controls.Add(list);
        list.Items.Add("LM Studio");
        list.Items.Add("LocalAI Launcher");
        list.Items.Add("OpenCode");
        var handle = list.Handle;

        var snapshot = new IconLayoutService().SnapshotFromView(handle, "primary", 96, () => handle);
        Assert.Equal(new[] { "LM Studio", "LocalAI Launcher", "OpenCode" },
            snapshot.Select(i => i.ItemName));
    });

    [Fact]
    public void Restore_AlternatesIndependentLayoutsInRealListView() => RunSta(() =>
    {
        using var form = new Forms.Form();
        using var list = new Forms.ListView { View = Forms.View.LargeIcon, AutoArrange = false, Width = 600, Height = 400 };
        form.Controls.Add(list);
        list.Items.Add("LM Studio");
        list.Items.Add("LocalAI Launcher");
        var handle = list.Handle;
        var icons = new IconLayoutService(() => handle);
        var layoutA = icons.Snapshot("primary", 0);
        Assert.Equal(2, layoutA.Count);
        var first = layoutA[0];
        list.Items[0].Position = new System.Drawing.Point(first.PosX + 200, first.PosY + 100);
        var layoutB = icons.Snapshot("primary", 0);
        Assert.NotEqual((first.PosX, first.PosY), (layoutB[0].PosX, layoutB[0].PosY));

        Assert.Equal(2, icons.Restore(layoutA));
        var restoredA = icons.Snapshot("primary", 0);
        Assert.Equal(layoutA.Select(i => (i.ItemName, i.PosX, i.PosY)),
            restoredA.Select(i => (i.ItemName, i.PosX, i.PosY)));
        Assert.Equal(2, icons.Restore(layoutB));
        var restoredB = icons.Snapshot("primary", 0);
        Assert.Equal(layoutB.Select(i => (i.ItemName, i.PosX, i.PosY)),
            restoredB.Select(i => (i.ItemName, i.PosX, i.PosY)));
    });

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
