using System.Reflection;
using System.Text;
using JBZUniversalTester.Models;
using JBZUniversalTester.Services;

namespace JBZUniversalTester.SelfTests;

internal static partial class Program
{
    private static void TestLeakResultFragmentedPayload()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var complete = typeof(WaterProofSerialService).GetMethod("HasCompleteUnterminatedResult", flags)!;
        bool Ready(string text) => (bool)complete.Invoke(null, [text])!;
        const string truncated = ":RESULT,-83.9,-80.3,0.0,0.0,0.0,";
        Assert(!Ready(truncated) && !Ready(":RESULT,1,2,3,4,5,") && !Ready(":RESULT,1,2,3,4,5,-"),
            "A trailing comma or partial numeric field cannot count as the sixth Leak result value");
        var buffer = new StringBuilder(truncated);
        buffer.Append("0.0,");
        Assert(Ready(buffer.ToString()) && Ready(":RESULT,83.9,80.3,0,0,0,0"),
            "The buffered RESULT becomes ready after its actual sixth value arrives, with or without trailing comma");
        Assert(!Ready(":RESULT,1,2,,4,5,6,7") && !Ready(":RESULT,1,2,3,4,5,NaN") &&
            !Ready(":PRESS,1,2,3,4,5,6"), "Empty or nonnumeric fields cannot shift channel positions or trigger a result");
        var service = new WaterProofSerialService();
        var profile = new WaterProofModelSettings { Enabled = true, Channel1Enabled = true,
            Channel2Enabled = false, Channel3Enabled = false, PressMin = 35, LeakLimit = 20 };
        var result = (WaterProofRunResult)typeof(WaterProofSerialService).GetMethod("ProcessLine",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [1, buffer.ToString(), profile, null, null])!;
        Assert(result.Passed && result.Channels.Count == 3 && result.Channels[0].FirstPressure == 83.9 &&
            result.Channels[0].SecondPressure == 80.3 && Math.Abs(result.Channels[0].Leak - 3.6) < 0.00001,
            "Fragment reassembly preserves the actual CH1 values and the existing pressure/leak evaluation");
        var finish = typeof(WaterProofSerialService).GetMethod("CanFinishPendingResult", flags)!;
        bool Done(string text, long idle) => (bool)finish.Invoke(null, [text, idle, 500])!;
        const string ch3 = ":RESULT,0,0,0,0,80,80.9";
        for (int i = 1; i < ch3.Length; i++)
            Assert(!Done(ch3[..i], 499), "Partial numeric field cannot complete a Leak command");
        Assert(Done(ch3, 500) && Done(ch3 + ",", 0) && !Done(ch3 + ",2", 500),
            "Configured idle boundary and trailing comma complete exactly six fields");
        profile.Channel1Enabled = false;
        profile.Channel3Enabled = true;
        profile.LeakLimit = .5;
        var process = typeof(WaterProofSerialService).GetMethod("ProcessLine",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var ch3Fail = (WaterProofRunResult)process.Invoke(service, [2, ch3, profile, null, null])!;
        Assert(!ch3Fail.Passed && ch3Fail.Channels[2].SecondPressure == 80.9,
            "CH3 receives the full decimal instead of passing on its integer prefix");
        foreach (string bad in new[] { ":RESULT,0,0,0,0,,80,80", ":RESULT,NaN,0,0,0,80,80", ch3 + ",7" })
        {
            bool rejected = false;
            try { process.Invoke(service, [3, bad, profile, null, null]); }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { rejected = true; }
            Assert(rejected, "Terminated RESULT rejects missing, nonfinite or extra fields");
        }
        service.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
