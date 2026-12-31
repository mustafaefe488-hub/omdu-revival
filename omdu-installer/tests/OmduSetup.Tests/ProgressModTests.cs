using System.Text.Json.Nodes;
using OmduSetup.Core;
using Xunit;

namespace OmduSetup.Tests;

public class ProgressModTests
{
    [Fact]
    public void MissingFileIsOriginalModeAndIsCreatedOnlyWhenTurnedOn()
    {
        using var t = new TempDir();
        string p = ProgressMod.PathIn(t.Path);
        Assert.False(ProgressMod.IsEnabled(t.Path));
        ProgressMod.SetEnabled(t.Path, false);
        Assert.False(File.Exists(p));
        ProgressMod.SetEnabled(t.Path, true);
        Assert.True(ProgressMod.IsEnabled(t.Path));
        var o = JsonNode.Parse(File.ReadAllText(p))!.AsObject();
        Assert.True((bool)o["Enabled"]!);
        Assert.Single(o);
    }

    [Fact]
    public void FlippingKeepsTheTuningFields()
    {
        using var t = new TempDir();
        string p = ProgressMod.PathIn(t.Path);
        File.WriteAllText(p, "{ // tuning\n \"XpFactor\": 1.50, \"enabled\": false, \"Steps\": [1, 2], \"Not\": \"iyi ilerleme ğ\", \"Sub\": { \"A\": null }, }");
        ProgressMod.SetEnabled(t.Path, true);
        Assert.True(ProgressMod.IsEnabled(t.Path));
        ProgressMod.SetEnabled(t.Path, false);
        Assert.False(ProgressMod.IsEnabled(t.Path));
        var o = JsonNode.Parse(File.ReadAllText(p))!.AsObject();   // strict JSON now
        Assert.Equal(5, o.Count);
        Assert.False((bool)o["Enabled"]!);
        Assert.Equal("1.50", o["XpFactor"]!.ToJsonString());
        Assert.Equal("[1,2]", o["Steps"]!.ToJsonString());
        Assert.Equal("iyi ilerleme ğ", (string)o["Not"]!);
        Assert.Equal("{\"A\":null}", o["Sub"]!.ToJsonString());
        Assert.False(File.Exists(Path.Combine(t.Path, ProgressMod.DamagedFileName)));
    }

    [Fact]
    public void FileAlreadyInTheWantedModeIsNotRewritten()
    {
        using var t = new TempDir();
        string text = "{\n  // my notes\n  \"Enabled\": true, \"XpFactor\": 2 }";
        File.WriteAllText(ProgressMod.PathIn(t.Path), text);
        ProgressMod.SetEnabled(t.Path, true);
        Assert.Equal(text, File.ReadAllText(ProgressMod.PathIn(t.Path)));
    }

    [Theory]
    [InlineData("{ \"Enabled\": true, \"XpFactor\": ")]
    [InlineData("")]
    [InlineData("[true]")]
    [InlineData("null")]
    [InlineData("{ \"XpFactor\": 1, \"XpFactor\": 2 }")]
    public void DamagedFileIsKeptAsideAndReplaced(string text)
    {
        foreach (bool on in new[] { true, false })
        {
            using var t = new TempDir();
            File.WriteAllText(ProgressMod.PathIn(t.Path), text);
            Assert.False(ProgressMod.IsEnabled(t.Path));
            ProgressMod.SetEnabled(t.Path, on);
            Assert.Equal(on, ProgressMod.IsEnabled(t.Path));
            Assert.Equal(on, (bool)JsonNode.Parse(File.ReadAllText(ProgressMod.PathIn(t.Path)))!["Enabled"]!);
            Assert.Equal(text, File.ReadAllText(Path.Combine(t.Path, ProgressMod.DamagedFileName)));
        }
    }

    [Theory]
    [InlineData("{ \"Enabled\": \"true\" }")]
    [InlineData("{ \"Enabled\": 1 }")]
    [InlineData("{ \"XpFactor\": 2 }")]
    public void OnlyTheBooleanTrueCounts(string text)
    {
        using var t = new TempDir();
        File.WriteAllText(ProgressMod.PathIn(t.Path), text);
        Assert.False(ProgressMod.IsEnabled(t.Path));
        ProgressMod.SetEnabled(t.Path, true);
        Assert.True(ProgressMod.IsEnabled(t.Path));
    }

    // accounts-mod is player data like accounts: counted for the "are you sure" question, kept or deleted with it.
    [Fact]
    public void UninstallTreatsModDataLikeTheOriginalData()
    {
        using var t = new TempDir();
        foreach (string dir in new[] { "accounts", ProgressMod.AccountsDirName })
            File.WriteAllText(Path.Combine(t.Sub(dir), "76561190000000001.json"), "{}");
        ProgressMod.SetEnabled(t.Path, true);
        File.WriteAllText(Path.Combine(t.Path, SetupEngine.ServerExeName), "x");
        Assert.Equal(2, SetupEngine.CountAccounts(t.Path));

        SetupEngine.RemoveInstallFiles(t.Path, keepData: true, skipFile: null, _ => { });
        Assert.Equal(2, SetupEngine.CountAccounts(t.Path));
        Assert.True(ProgressMod.IsEnabled(t.Path));
        Assert.False(File.Exists(Path.Combine(t.Path, SetupEngine.ServerExeName)));

        SetupEngine.RemoveInstallFiles(t.Path, keepData: false, skipFile: null, _ => { });
        Assert.Empty(Directory.EnumerateFileSystemEntries(t.Path));
    }
}
