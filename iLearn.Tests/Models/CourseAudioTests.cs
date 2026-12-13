using iLearn.Audio;
using iLearn.Services;
using Xunit;

namespace iLearn.Tests.Models;

public sealed class CourseAudioTests
{
    private static LessonRecord Lesson(string id, string time) => new()
    {
        ResourceId = id, Course = "示例课程", Title = "示例课程_录播", Date = "2025-01-01", Time = time
    };

    [Theory]
    [InlineData("示例课程_录播_2025-01-01 08_00-09_40.mp3")]
    [InlineData("示例课程_录播_2025-01-01 08_00-09_40_HDMI.mp4")]
    [InlineData("示例课程_录播_2025-01-01 08_00-09_40_片段-02-a1b2c3.mp3")]
    public void DateAndTimeSelectTheCorrectLesson(string name)
    {
        var rows = new[] { Lesson("am", "08:00-09:40"), Lesson("pm", "13:30-15:10") };
        Assert.Equal("am", Assert.Single(CourseLibrary.Candidates(name, rows, true)).ResourceId);
    }

    [Fact]
    public void DuplicateNamesStayAmbiguous()
    {
        var rows = new[] { Lesson("a", "08:00-09:40"), Lesson("b", "08:00-09:40") };
        Assert.Empty(CourseLibrary.Candidates("示例课程.mp3", rows, true));
        Assert.Equal(2, CourseLibrary.Candidates("示例课程_录播_2025-01-01 08_00-09_40.mp3", rows, true).Length);
        Assert.Empty(CourseLibrary.Candidates("示例课程_录播_2025-01-01 13_30-15_10.mp3", rows, true));
    }

    [Fact]
    public async Task SubtitleOffsetAppliedOnce()
    {
        var folder = Directory.CreateTempSubdirectory("iLearn-cues-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "transcript.srt"),
                "1\n00:00:15,000 --> 00:00:18,000\n动态规划\n", TestContext.Current.CancellationToken);
            var cues = await SubtitleService.LoadTranscriptAsync(folder.FullName, 52 * 60, true,
                TestContext.Current.CancellationToken, preferRelative: true);
            Assert.Equal(3135d, Assert.Single(cues).Start);
        }
        finally { folder.Delete(true); }
    }
}
