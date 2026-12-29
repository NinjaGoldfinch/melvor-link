using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class LevelProgressTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    static readonly TimeSpan TwoSeconds = TimeSpan.FromSeconds(2);

    static double[] Samples(int count, double each) => Enumerable.Repeat(each, count).ToArray();

    [Fact]
    public void ComputesRateRoundedAndNextLevelTimeFromUnroundedXpLeft()
    {
        // 30 samples of 2 XP at 2 s = 60 XP in 60 s -> 3600 XP/h.
        // 100.5 XP left rounds up to 101 for display, while next_level_at uses 100.5 -> 100.5 s away.
        var reading = new SkillReading("MelvorBase:Woodcutting", "Woodcutting", 34, false, 810.9, 100.5, Samples(30, 2));

        SkillInfo skill = Assert.Single(LevelProgress.Skills(Noon, TwoSeconds, [reading]));

        Assert.Equal(new SkillInfo(
            "MelvorBase:Woodcutting",
            "Woodcutting",
            34,
            810,
            101,
            3600,
            Noon.AddSeconds(100.5)), skill);
    }

    [Fact]
    public void NeedsAtLeastSixtySecondsOfSamplesForRateAndTime()
    {
        SkillReading ReadingWith(int count) =>
            new("MelvorBase:Woodcutting", "Woodcutting", 34, false, 810, 1245, Samples(count, 2));

        SkillInfo under = Assert.Single(LevelProgress.Skills(Noon, TwoSeconds, [ReadingWith(29)]));
        Assert.Null(under.XpPerHour);
        Assert.Null(under.NextLevelAt);
        Assert.Equal(810, under.XpIntoLevel);
        Assert.Equal(1245, under.XpToNextLevel);

        SkillInfo enough = Assert.Single(LevelProgress.Skills(Noon, TwoSeconds, [ReadingWith(30)]));
        Assert.Equal(3600, enough.XpPerHour);
        Assert.NotNull(enough.NextLevelAt);
    }

    [Fact]
    public void ZeroGainOrEmptySamplesGiveNullRateAndNoDivisionByZero()
    {
        // 5 minutes (150 samples at 2 s) of zeros -> null, not 0.
        var fiveMinutesZero = new SkillReading("MelvorBase:Mining", "Mining", 10, false, 50, 200, Samples(150, 0));
        SkillInfo zero = Assert.Single(LevelProgress.Skills(Noon, TwoSeconds, [fiveMinutesZero]));
        Assert.Null(zero.XpPerHour);
        Assert.Null(zero.NextLevelAt);

        // Empty sample list with zero sample period -> null and does not throw.
        var emptySamples = new SkillReading("MelvorBase:Mining", "Mining", 10, false, 50, 200, []);
        SkillInfo empty = Assert.Single(LevelProgress.Skills(Noon, TimeSpan.Zero, [emptySamples]));
        Assert.Null(empty.XpPerHour);
        Assert.Null(empty.NextLevelAt);
    }

    [Fact]
    public void AtLevelCapKeepsRateAndSetsLevelFieldsToNull()
    {
        // Game reports ProgressToNextLevel = 1 and XpToNextLevel = 0 at the cap; both and NextLevelAt must be null.
        var capped = new SkillReading("MelvorBase:Fishing", "Fishing", 99, true, 1, 0, Samples(300, 10));

        SkillInfo skill = Assert.Single(LevelProgress.Skills(Noon, TwoSeconds, [capped]));

        Assert.Equal(new SkillInfo("MelvorBase:Fishing", "Fishing", 99, null, null, 18000, null), skill);
    }

    [Fact]
    public void MultipleSkillsDropZeroGainSortByGainThenIdAndIncludeUnderSixtySeconds()
    {
        SkillReading[] readings =
        [
            new("MelvorBase:Strength", "Strength", 40, false, 100, 900, Samples(150, 4)),   // 600 XP -> 7200/h
            new("MelvorBase:Defence", "Defence", 40, false, 200, 800, Samples(150, 0)),     // 0 XP -> dropped
            new("MelvorBase:Attack", "Attack", 40, false, 300, 700, Samples(150, 4)),       // 600 XP -> 7200/h, before Strength by id
            new("MelvorBase:Hitpoints", "Hitpoints", 42, false, 400, 600, Samples(150, 6)), // 900 XP -> 10800/h, first
        ];

        IReadOnlyList<SkillInfo> result = LevelProgress.Skills(Noon, TwoSeconds, readings);

        Assert.Equal(["MelvorBase:Hitpoints", "MelvorBase:Attack", "MelvorBase:Strength"], result.Select(s => s.Id));
        Assert.Equal([10800L, 7200L, 7200L], result.Select(s => s.XpPerHour));
        Assert.Equal([Noon.AddSeconds(200), Noon.AddSeconds(350), Noon.AddSeconds(450)], result.Select(s => s.NextLevelAt));

        // Under 60 s covered: skills with gain > 0 are still listed with null rate and time; none with XP gives empty list.
        SkillReading[] early =
        [
            new("MelvorBase:Strength", "Strength", 40, false, 100, 900, Samples(10, 5)),
            new("MelvorBase:Defence", "Defence", 40, false, 200, 800, Samples(10, 0)),
        ];
        SkillInfo onlyEarly = Assert.Single(LevelProgress.Skills(Noon, TwoSeconds, early));
        Assert.Equal("MelvorBase:Strength", onlyEarly.Id);
        Assert.Null(onlyEarly.XpPerHour);
        Assert.Null(onlyEarly.NextLevelAt);

        Assert.Empty(LevelProgress.Skills(Noon, TwoSeconds, [
            new("MelvorBase:Attack", "Attack", 40, false, 100, 900, Samples(10, 0)),
            new("MelvorBase:Defence", "Defence", 40, false, 200, 800, Samples(10, 0)),
        ]));
    }

    [Fact]
    public void HalfPointLeftIsShownAsOne()
    {
        var reading = new SkillReading("MelvorBase:Cooking", "Cooking", 20, false, 50, 0.5, Samples(30, 1));
        SkillInfo skill = Assert.Single(LevelProgress.Skills(Noon, TwoSeconds, [reading]));
        Assert.Equal(1, skill.XpToNextLevel);
    }

    [Fact]
    public void VerySlowRateReturnsNullTimeWithoutOverflow()
    {
        // 1e-6 XP in 60 s with 1e9 XP left -> far beyond 100 years.
        var reading = new SkillReading("MelvorBase:Agility", "Agility", 98, false, 0, 1_000_000_000, [1e-6, .. Samples(29, 0)]);

        SkillInfo skill = Assert.Single(LevelProgress.Skills(Noon, TwoSeconds, [reading]));

        Assert.NotNull(skill.XpPerHour);
        Assert.Null(skill.NextLevelAt);
    }

    [Fact]
    public void HandBuiltFightReadingsMatchContractExamples()
    {
        var at = new DateTimeOffset(2026, 12, 29, 6, 30, 1, TimeSpan.FromHours(13));
        SkillReading[] readings =
        [
            new("MelvorBase:ExampleMasteredSkill", "Example Mastered Skill", 99, true, 1, 0, Samples(300, 2000.0 / 300)),
            new("MelvorBase:ExampleSkill", "Example Skill", 62, false, 12400, 6000, Samples(300, 20)),
        ];

        IReadOnlyList<SkillInfo> actual = LevelProgress.Skills(at, TwoSeconds, readings);

        foreach (string file in new[] { "snapshot.json", "status-response.json" })
        {
            using JsonDocument example = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", file)));
            JsonElement expectedSkills = example.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("skills");
            JsonElement actualSkills = JsonSerializer.SerializeToElement(actual, Wire.Options);
            Assert.True(
                JsonElement.DeepEquals(expectedSkills, actualSkills),
                $"{file} action.skills differs:\nExpected:\n{expectedSkills}\nActual:\n{actualSkills}");
        }
    }
}
