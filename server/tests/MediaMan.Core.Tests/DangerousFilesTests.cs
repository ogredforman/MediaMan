namespace MediaMan.Core.Tests;

public class DangerousFilesTests
{
    [Theory]
    [InlineData("setup.exe")]
    [InlineData("Movie/SETUP.EXE")]
    [InlineData("Movie\\run.Bat")]
    [InlineData("a/b/c.pif")]
    [InlineData("codec.exe.")]
    [InlineData("codec.exe . ")]
    [InlineData("player.js")]
    public void Dangerous_extensions_are_caught_whatever_the_case_or_trailing_dots(string path)
    {
        DangerousFiles.Is(path).Should().BeTrue();
    }

    [Theory]
    [InlineData("Movie/Movie.mkv")]
    [InlineData("Movie/readme.txt")]
    [InlineData("Movie/movie.exe.mkv")]
    [InlineData("setup.exe/movie")]
    [InlineData("exe")]
    [InlineData(".json")]
    public void Other_files_are_not(string path)
    {
        DangerousFiles.Is(path).Should().BeFalse();
    }
}
