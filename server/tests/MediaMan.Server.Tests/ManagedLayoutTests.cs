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
    [InlineData("CON", null, "CON_")]
    [InlineData("nul", null, "nul_")]
    [InlineData("Aux.", null, "Aux_")]
    [InlineData("Com1.Something", null, "Com1_.Something")]
    [InlineData("LPT9 .x", null, "LPT9_ .x")]
    [InlineData("COM¹", null, "COM¹_")]
    [InlineData("PRN", 2000, "PRN (2000)")]
    [InlineData("Conan", null, "Conan")]
    [InlineData("COM10", null, "COM10")]
    public void Names_lose_what_no_file_system_takes(string name, int? year, string expected) =>
        ManagedLayout.FolderName(name, year).Should().Be(expected);

    public static TheoryData<string, int?, string> LongNames => new()
    {
        { new string('a', 300), 1999, new string('a', 120) + " (1999)" },
        { new string('é', 100), null, new string('é', 60) },
        { string.Concat(Enumerable.Repeat("👍🏽", 20)), null, string.Concat(Enumerable.Repeat("👍🏽", 15)) },
        { new string('a', 118) + " . bcd", null, new string('a', 118) },
        { new string('a', 119) + "e\u0301", null, new string('a', 119) }, // the accent never leaves its letter behind
    };

    [Theory]
    [MemberData(nameof(LongNames))]
    public void Long_titles_are_cut_on_whole_characters(string name, int? year, string expected) =>
        ManagedLayout.FolderName(name, year).Should().Be(expected);
}
