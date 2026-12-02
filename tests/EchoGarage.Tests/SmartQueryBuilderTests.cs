using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Tests;

public sealed class SmartQueryBuilderTests
{
    [Fact]
    public void NewFields_AreRegisteredWithExpectedLabelsAndOperators()
    {
        var composer = SmartFieldCatalog.Find("composer");
        Assert.NotNull(composer);
        Assert.Equal("作曲家", composer!.Label);
        Assert.False(composer.IsNumeric);
        Assert.Same(SmartFieldCatalog.TextOperators, composer.Operators);

        var bitrate = SmartFieldCatalog.Find("bitrate");
        Assert.NotNull(bitrate);
        Assert.Equal("比特率 (kbps)", bitrate!.Label);
        Assert.True(bitrate.IsNumeric);
        Assert.Same(SmartFieldCatalog.NumberOperators, bitrate.Operators);

        var sampleRate = SmartFieldCatalog.Find("sampleRate");
        Assert.NotNull(sampleRate);
        Assert.Equal("采样率 (Hz)", sampleRate!.Label);
        Assert.True(sampleRate.IsNumeric);

        var discNumber = SmartFieldCatalog.Find("discNumber");
        Assert.NotNull(discNumber);
        Assert.Equal("碟片号", discNumber!.Label);
        Assert.True(discNumber.IsNumeric);

        var fileSize = SmartFieldCatalog.Find("fileSize");
        Assert.NotNull(fileSize);
        Assert.Equal("文件大小 (MB)", fileSize!.Label);
        Assert.True(fileSize.IsNumeric);
    }

    [Fact]
    public void ComposerRule_GeneratesTextPredicate()
    {
        var query = SmartQueryBuilder.Build(new SmartPlaylistDefinition
        {
            Rules = [new SmartRule { Field = "composer", Operator = "contains", Value = "Demo Composer" }]
        });

        Assert.Contains("COALESCE(t.Composer, '') LIKE @r0 ESCAPE '\\'", query.WhereSql);
        Assert.Equal("%Demo Composer%", query.Parameters["@r0"]);
    }

    [Theory]
    [InlineData("bitrate", "greaterOrEqual", "320", "COALESCE(t.Bitrate, 0) >= @r0", 320.0)]
    [InlineData("sampleRate", "equals", "96000", "COALESCE(t.SampleRate, 0) = @r0", 96000.0)]
    [InlineData("discNumber", "equals", "2", "COALESCE(t.DiscNumber, 0) = @r0", 2.0)]
    [InlineData("fileSize", "greaterThan", "25.5", "COALESCE(t.FileSize, 0) / 1048576.0 > @r0", 25.5)]
    public void NewNumericFields_GenerateExpectedSqlAndParameters(
        string field,
        string op,
        string value,
        string expectedClause,
        double expectedNumber)
    {
        var query = SmartQueryBuilder.Build(new SmartPlaylistDefinition
        {
            Rules = [new SmartRule { Field = field, Operator = op, Value = value }]
        });

        Assert.Contains(expectedClause, query.WhereSql);
        Assert.Equal(expectedNumber, Assert.IsType<double>(query.Parameters["@r0"]));
    }
}
