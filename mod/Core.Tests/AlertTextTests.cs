using System.Globalization;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class AlertTextTests
{
    [Fact]
    public void SwitchedOffNamesOnlyTheCharacterAndTheActivity()
    {
        (string title, string? body) = AlertText.SwitchedOff("Hero", new ActionInfo("MelvorBase:Woodcutting", "Oak"));

        Assert.Equal("🔕 Alert switched off", title);
        Assert.Equal("Hero · Woodcutting: Oak", body);
    }

    static readonly DateTimeOffset Base = new(2026, 12, 29, 2, 51, 0, TimeSpan.FromHours(13));

    [Theory]
    [InlineData(59, "less than a minute")]
    [InlineData(60, "about 1 minute")]
    [InlineData(59 * 60, "about 59 minutes")]
    [InlineData(60 * 60, "about 1 hour")]
    [InlineData(23 * 3600 + 59 * 60, "about 23 hours")]
    [InlineData(24 * 3600, "about 1 day")]
    [InlineData(3 * 86400, "about 3 days")]
    public void LeftFormatsBoundariesAndSingulars(int seconds, string expected) =>
        Assert.Equal(expected, AlertText.Left(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void ClockFormatsMidnightNoonAndCrossesOffsetsAndMidnight()
    {
        TimeSpan plus13 = TimeSpan.FromHours(13);
        Assert.Equal("12:00 am", AlertText.Clock(new DateTimeOffset(2026, 12, 29, 0, 0, 0, plus13), plus13));
        Assert.Equal("12:00 pm", AlertText.Clock(new DateTimeOffset(2026, 12, 29, 12, 0, 0, plus13), plus13));
        Assert.Equal("3:19 am", AlertText.Clock(new DateTimeOffset(2026, 12, 29, 3, 19, 0, plus13), plus13));
        Assert.Equal("1:50 pm", AlertText.Clock(new DateTimeOffset(2026, 12, 29, 13, 50, 0, plus13), plus13));

        // runs_out_at in UTC converted to snapshot's +13:00 offset, crossing midnight.
        DateTimeOffset utc = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("1:00 am", AlertText.Clock(utc, plus13));

        // SupplyOpen uses snapshot's TakenAt offset even when runs_out_at has a different offset.
        DateTimeOffset takenAt = new(2026, 12, 29, 23, 30, 0, plus13);
        DateTimeOffset runsOutUtc = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero); // 01:00 am +13:00 (1h30m later)
        (string _, string? body) = AlertText.SupplyOpen(
            "🍖", "Cooked Trout", "MelvorBase:Cooked_Trout", 212, runsOutUtc, takenAt, null, "Sam", null);
        Assert.Equal("212 left, gone in about 1 hour (1:00 am).\n\nSam", body);
    }

    [Fact]
    public void FormattingIgnoresCurrentCulture()
    {
        var custom = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        custom.NumberFormat.NumberGroupSeparator = ".";
        custom.NumberFormat.NumberDecimalSeparator = ",";
        custom.NumberFormat.NativeDigits = ["٠", "١", "٢", "٣", "٤", "٥", "٦", "٧", "٨", "٩"];
        custom.NumberFormat.DigitSubstitution = DigitShapes.NativeNational;
        custom.DateTimeFormat.AMDesignator = "XX";
        custom.DateTimeFormat.PMDesignator = "YY";
        custom.DateTimeFormat.TimeSeparator = ".";

        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = custom;

            Assert.Equal("2,305", AlertText.Number(2305));
            Assert.Equal("3:19 am", AlertText.Clock(Base.AddMinutes(28), Base.Offset));
            Assert.Equal("about 28 minutes", AlertText.Left(TimeSpan.FromMinutes(28)));
            (string title, string? body) = AlertText.BankOpen(3, 2305, "Sam", null);
            Assert.Equal("🎒 Bank nearly full", title);
            Assert.Equal("3 slots left of 2,305.\n\nSam", body);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void SingularsAreUsedAcrossAlerts()
    {
        (string farmTitle, string? farmBody) = AlertText.FarmingOpen(1, 1, Base.AddHours(1), Base, "Sam", null);
        Assert.Equal("🌱 1 plot is ready", farmTitle);
        Assert.Equal("1 growing, the next in about 1 hour (3:51 am).\n\nSam", farmBody);

        (string bankTitle, string? bankBody) = AlertText.BankOpen(1, 2305, "Sam", null);
        Assert.Equal("🎒 Bank nearly full", bankTitle);
        Assert.Equal("1 slot left of 2,305.\n\nSam", bankBody);

        (string resolvedTitle, string? resolvedBody) = AlertText.BankResolved(1, 2305, "Sam", null);
        Assert.Equal("✅ Bank has room again", resolvedTitle);
        Assert.Equal("1 slot left of 2,305.\n\nSam", resolvedBody);

        (string wineTitle, string? wineBody) = AlertText.WineOut("Example Wine", "MelvorBase:Wine", 1, "Sam", null);
        Assert.Equal("🛑 Out of Example Wine", wineTitle);
        Assert.Equal("1 plot is empty.\n\nSam", wineBody);

        Assert.Equal("1 minute", AlertText.Duration(TimeSpan.FromMinutes(1)));
        Assert.Equal("1 hour 1 minute", AlertText.Duration(TimeSpan.FromMinutes(61)));
        Assert.Equal("1 day 1 hour", AlertText.Duration(TimeSpan.FromHours(25)));
    }

    [Fact]
    public void HostileAndLongNamesAreCleanedAndCutWithoutSplittingSurrogatePairs()
    {
        // Control chars, line breaks, U+2028/U+2029, bidi controls, lone surrogates.
        Assert.Equal("BadName", AlertText.Clean("  \0\t\r\nBad\u2028\u2029\u202e\ud800Name\udc00\x7f  "));
        Assert.Equal("Cooked_Trout", AlertText.Name(" \n\r\u2028 ", "MelvorBase:Cooked_Trout"));
        Assert.Equal("", AlertText.Name(null, null));

        // 49 ASCII chars + 1 emoji (2 UTF-16 chars) -> cut at 49, no lone surrogate left.
        string atBoundary = new string('a', 49) + "🍖";
        string cut = AlertText.Clean(atBoundary);
        Assert.Equal(49, cut.Length);
        Assert.Equal(new string('a', 49), cut);

        // Title cut at 200 without splitting surrogate pair.
        string longTitleInput = new string('x', 199) + "🍖";
        string cutTitle = AlertText.Cut(longTitleInput, AlertText.MaxTitleLength);
        Assert.Equal(199, cutTitle.Length);

        // Last line: hostile and very long values in character, skill, and target.
        string longChar = new string('C', 60) + "\n\r\u2028";
        string longSkill = new string('S', 60) + "\t\u2029";
        string longTarget = new string('T', 60) + "\ud800\n";
        var action = new ActionInfo("MelvorBase:Custom", longTarget, [new SkillInfo("MelvorBase:Custom", longSkill, 10, 0, 10, null, null)]);
        string? body = AlertText.Body(["Line 1."], longChar, action);
        Assert.NotNull(body);
        string lastLine = body!.Split('\n')[^1];
        Assert.Equal($"{new string('C', 50)} · {new string('S', 50)}: {new string('T', 50)}", lastLine);

        // Empty target leaves no colon; empty character leaves no separator; both empty leaves no trailing blank lines.
        Assert.Equal("Sam · Fighting", AlertText.Body([], "Sam", new ActionInfo("MelvorBase:Combat", " \n\r ")));
        Assert.Equal("Fighting: Goblin", AlertText.Body([], " \n\r ", new ActionInfo("MelvorBase:Combat", "Goblin")));
        Assert.Equal("Line 1.", AlertText.Body(["Line 1."], " \n ", null));
        Assert.Null(AlertText.Body([], " \n ", null));
    }

    [Fact]
    public void BodyOverSixHundredCharactersDropsDetailLinesFromEndAndKeepsLastLine()
    {
        string[] lines =
        [
            new string('1', 150),
            new string('2', 150),
            new string('3', 150),
            new string('4', 150),
            new string('5', 150),
        ];
        var action = new ActionInfo("MelvorBase:Hunting", "Wild Wolf");

        string? body = AlertText.Body(lines, "Sam", action);

        Assert.NotNull(body);
        Assert.True(body!.Length <= AlertText.MaxBodyLength);
        Assert.EndsWith("\n\nSam · Hunting: Wild Wolf", body);
        Assert.Contains(lines[0], body);
        Assert.Contains(lines[1], body);
        Assert.Contains(lines[2], body);
        Assert.DoesNotContain(lines[3], body);
        Assert.DoesNotContain(lines[4], body);

        // Even if one single line exceeds 600 chars, dropping it keeps the last line.
        string? singleTooLong = AlertText.Body([new string('x', 590)], "Sam", action);
        Assert.Equal("Sam · Hunting: Wild Wolf", singleTooLong);
    }

    [Fact]
    public void IdleOpenIncludesKnownReasonWithoutBodyReasonLine()
    {
        var crafting = new ActionInfo("MelvorBase:Crafting", "Leather Body",
            [new SkillInfo("MelvorBase:Crafting", "Crafting", 50, 0, 100, null, null)]);
        var hunting = new ActionInfo("MelvorBase:Hunting", "Wild Wolf");

        (string t1, string? b1) = AlertText.IdleOpen(
            crafting, TimeSpan.FromMinutes(185), "Sam", null,
            new StopReason(StopCauseKind.OutOfSupply, "MelvorBase:Leather", "Leather"));
        Assert.Equal("⏸️ Crafting stopped: out of Leather", t1);
        Assert.Equal("Leather Body, level 50, for 3 hours 5 minutes.\n\nSam", b1);

        (string t2, _) = AlertText.IdleOpen(crafting, null, "Sam", null, new StopReason(StopCauseKind.OutOfSupply));
        Assert.Equal("⏸️ Crafting stopped: out of materials", t2);

        (string t3, _) = AlertText.IdleOpen(hunting, null, "Sam", null, new StopReason(StopCauseKind.OutOfSupply));
        Assert.Equal("⏸️ Hunting stopped: out of traps", t3);

        (string t4, _) = AlertText.IdleOpen(
            new ActionInfo("MelvorBase:Mining", "Mithril"), null, "Sam", null,
            new StopReason(StopCauseKind.BankFull));
        Assert.Equal("⏸️ Mining stopped: the bank is full", t4);
    }

    [Fact]
    public void RanchingBankAndFeedTextHandleSingularsAndRates()
    {
        var hunt = new ActionInfo("MelvorBase:Hunting", "Wild Wolf");

        (string rTitle, string? rBody) = AlertText.RanchingOpen("Sam", hunt, new RanchingNeeds(1, 1, 71, 2, 1, 2));
        Assert.Equal("🐄 Ranching needs you", rTitle);
        Assert.Equal(
            "✋ 1 animal wants to be petted\n"
            + "🔨 1 enclosure needs a repair (lowest 71%)\n"
            + "🌾 Animals are hungry in 2 enclosures\n"
            + "💔 Animals are unhappy in 1 enclosure\n"
            + "🧸 Animals are not satisfied in 2 enclosures\n\nSam · Hunting: Wild Wolf",
            rBody);

        (string bTitle, string? bBody) = AlertText.BankFull(
            "Sam", hunt, [new LostItem("MelvorBase:Raw_Lobster", "Raw Lobster"), new LostItem("MelvorBase:Ring", "Example Ring")]);
        Assert.Equal("🛑 Bank is full", bTitle);
        Assert.Equal("Lost: Raw Lobster, Example Ring.\n\nSam · Hunting: Wild Wolf", bBody);

        (string lTitle, string? lBody) = AlertText.ItemsLost(
            [new LostItem("MelvorBase:Raw_Lobster", "Raw Lobster")], "Sam", hunt);
        Assert.Equal("🎒 Items are being lost", lTitle);
        Assert.Equal("Lost: Raw Lobster.\n\nSam · Hunting: Wild Wolf", lBody);

        var hay = new FeedSupply("MelvorBase:Hay", "Hay", 2640, 240, Base.AddHours(11));
        (string fTitle, string? fBody) = AlertText.FeedOpen(hay, TimeSpan.FromHours(1), Base, "Sam", hunt);
        Assert.Equal("🌾 Hay running low", fTitle);
        Assert.Equal("2,640 left, 240 an hour, gone in about 11 hours (1:51 pm).\n\nSam · Hunting: Wild Wolf", fBody);

        // Unknown interval omits hourly rate; 30m interval doubles per-feeding rate.
        Assert.Equal(
            "2,640 left, gone in about 11 hours (1:51 pm).\n\nSam · Hunting: Wild Wolf",
            AlertText.FeedOpen(hay, null, Base, "Sam", hunt).Body);
        Assert.Equal(
            "2,640 left, 480 an hour, gone in about 11 hours (1:51 pm).\n\nSam · Hunting: Wild Wolf",
            AlertText.FeedOpen(hay, TimeSpan.FromMinutes(30), Base, "Sam", hunt).Body);

        // FeedOut rounds per-feeding up when some is left and omits detail line at 0.
        (string foTitle, string? foBody) = AlertText.FeedOut(
            new FeedSupply("MelvorBase:Hay", "Hay", 12, 239.2, Base), "Sam", hunt);
        Assert.Equal("🛑 Out of Hay", foTitle);
        Assert.Equal("12 left, a feeding needs 240.\n\nSam · Hunting: Wild Wolf", foBody);
        Assert.Equal(
            "Sam · Hunting: Wild Wolf",
            AlertText.FeedOut(new FeedSupply("MelvorBase:Hay", "Hay", 0, 240, Base), "Sam", hunt).Body);
    }
}
