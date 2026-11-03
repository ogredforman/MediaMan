using MediaMan.Server.LibraryApi;

namespace MediaMan.Server.Tests;

/// <summary>The Managed library layout (SPEC §7.7 step 3): folder names every file system takes.</summary>
public sealed class ManagedLayoutTests
{
    private static readonly string _root = Path.Combine(Path.GetTempPath(), "Managed");

    [Fact]
    public void Movies_and_seasons_go_in_their_own_folders()
    {
        ManagedLayout.MovieFolder(_root, "The Matrix", 1999).Should().Be(Path.Combine(_root, "Movies", "The Matrix (1999)"));
        ManagedLayout.SeasonFolder(_root, "Breaking Bad", 2008, 1).Should().Be(Path.Combine(_root, "Shows", "Breaking Bad (2008)", "Season 01"));
        ManagedLayout.SeasonFolder(_root, "Doctor Who", null, 0).Should().Be(Path.Combine(_root, "Shows", "Doctor Who", "Season 00"));
    }

    [Theory]
    [InlineData("Mission: Impossible", 1996, "Mission - Impossible (1996)")]
    [InlineData("Re:Zero", null, "Re-Zero")]
    [InlineData("What If...?", 2021, "What If (2021)")]
    [InlineData("AC/DC: Live <at> \"Donington\" | *", null, "AC-DC - Live at Donington")]
    [InlineData(".hack//Sign", 2002, "hack--Sign (2002)")]
    [InlineData("  Tabs\tand   spaces  ", null, "Tabs and spaces")]
    [InlineData("???", 2000, "Untitled (2000)")]
    public void Names_lose_what_no_file_system_takes(string name, int? year, string expected) =>
        ManagedLayout.FolderName(name, year).Should().Be(expected);
}
