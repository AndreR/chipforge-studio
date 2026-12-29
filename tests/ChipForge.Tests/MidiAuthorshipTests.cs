using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

/// <summary>Song-header author / copyright come from the MIDI metadata only, never from the file name.</summary>
public sealed class MidiAuthorshipTests
{
    private static readonly byte[] MinimalSmf = TestMidiBuilder.BuildSingleTrackSmf(
        [0x00, 0x90, 0x3C, 0x64, 0x60, 0x80, 0x3C, 0x00, 0x00, 0xFF, 0x2F, 0x00]);

    private static byte[] BuildSmfWithMeta(string? composerText, string? copyrightText)
    {
        var body = new List<byte>();
        if (copyrightText is not null)
        {
            byte[] cr = Encoding.UTF8.GetBytes(copyrightText);
            body.AddRange([0x00, 0xFF, 0x02, (byte)cr.Length]);
            body.AddRange(cr);
        }
        if (composerText is not null)
        {
            byte[] tx = Encoding.UTF8.GetBytes(composerText);
            body.AddRange([0x00, 0xFF, 0x01, (byte)tx.Length]);
            body.AddRange(tx);
        }
        body.AddRange([0x00, 0x90, 0x3C, 0x64, 0x60, 0x80, 0x3C, 0x00, 0x00, 0xFF, 0x2F, 0x00]);

        return TestMidiBuilder.BuildSingleTrackSmf([.. body]);
    }

    [Theory]
    [InlineData("02-settlers.mid")]
    [InlineData("anno 1602 - fight 2.mid")]
    [InlineData("arcadelt_ave_maria.mid")]
    [InlineData("whatever - Arr. Someone.mid")]
    public void FileNameNeverProducesAuthorOrCopyright(string fileName)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cf_author_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, MinimalSmf);
        try
        {
            var (author, copyright) = MidiParser.ExtractMidiAuthorship(path);
            Assert.Equal(string.Empty, author);
            Assert.Equal(string.Empty, copyright);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EmbeddedMetadataIsExtractedAndTruncatedTo31Chars()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cf_author_meta_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "song.mid");
        File.WriteAllBytes(path, BuildSmfWithMeta(
            composerText: "Composed by Example Composer Name",
            copyrightText: "(c) 2026 Very Long Copyright Holder Organisation Inc."));
        try
        {
            var (author, copyright) = MidiParser.ExtractMidiAuthorship(path);
            Assert.False(string.IsNullOrEmpty(author));
            Assert.True(author.Length <= 31, $"Author exceeded 31 chars: '{author}' ({author.Length})");
            Assert.Contains("Example Composer", author);

            Assert.False(string.IsNullOrEmpty(copyright));
            Assert.True(copyright.Length <= 31, $"Copyright exceeded 31 chars: '{copyright}' ({copyright.Length})");
            Assert.StartsWith("2026 ", copyright);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MissingFileYieldsEmptyAuthorship()
    {
        var (author, copyright) = MidiParser.ExtractMidiAuthorship(
            Path.Combine(Path.GetTempPath(), $"cf_no_such_file_{Guid.NewGuid():N}.mid"));
        Assert.Equal(string.Empty, author);
        Assert.Equal(string.Empty, copyright);
    }
}
