using ASync.App.Android;

namespace ASync.App.Tests;

/// <summary>Android's reasons for ending the app and its jobs, in words (src/ASync.App.Android/Shared/AndroidEndings.cs).</summary>
public class AndroidEndingsTests
{
    [Fact]
    public void OnlyWhatAsyncDidWrong_GoesToTheServer()
    {
        Assert.Equal([4, 5, 6, 7, 9], Enumerable.Range(0, 20).Where(AndroidEndings.IsWrong));
        Assert.Equal("it did not respond", AndroidEndings.Exit(6));
        Assert.Equal("Android gave no reason (99)", AndroidEndings.Exit(99));
        Assert.Equal("today's background time for ASync is used up", AndroidEndings.Stop(10));
        Assert.Equal("Android gave no reason (-256)", AndroidEndings.Stop(-256));
    }
}
