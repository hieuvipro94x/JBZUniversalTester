using System.Diagnostics;
using System.Reflection;
using JBZUniversalTester.Services;
using JBZUniversalTester.Models;

namespace JBZUniversalTester.SelfTests;

internal static partial class Program
{
    private static void TestResistanceTraceTiming()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        MethodInfo recovery = typeof(D2xxBoardTransport).GetMethod("RunResistanceRecoveryAsync", flags)!;
        MethodInfo gap = typeof(D2xxBoardTransport).GetMethod("WaitForResistanceCommandGapAsync", flags)!;
        Task Gap(long timestamp, CancellationToken token = default) => (Task)gap.Invoke(null, [timestamp, token])!;
        long expiredTx = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        Assert(Gap(expiredTx).IsCompletedSuccessfully,
            "Already elapsed native TX spacing is not followed by another full 350 ms wait");
        long freshTx = Stopwatch.GetTimestamp();
        Gap(freshTx).GetAwaiter().GetResult();
        Assert(Stopwatch.GetElapsedTime(freshTx).TotalMilliseconds >= 350,
            "Native TX deadline never shortens the original hardware's 350 ms interval");
        using var cancel = new CancellationTokenSource();
        Task waiting = Gap(Stopwatch.GetTimestamp(), cancel.Token);
        cancel.Cancel();
        bool cancelled = false;
        try { waiting.GetAwaiter().GetResult(); } catch (OperationCanceledException) { cancelled = true; }
        Assert(cancelled, "Resistance command waits remain cancellable");

        OnSettingsDispatcher(() =>
        {
            var commands = new List<string>();
            var writes = new List<long>();
            var waits = new List<long>();
            Func<byte[], CancellationToken, Task<long>> write = (command, token) => Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                commands.Add(Convert.ToHexString(command));
                long nativeTx = Stopwatch.GetTimestamp();
                writes.Add(nativeTx);
                return nativeTx;
            }, token);
            Func<long, CancellationToken, Task> wait = async (timestamp, token) =>
            {
                waits.Add(timestamp);
                await Task.Delay(1, token).ConfigureAwait(false);
            };
            Task running = (Task)recovery.Invoke(null, [write, wait, CancellationToken.None])!;
            // Deliberately do not pump the UI while the control sequence runs.
            // No native device is opened: the writer records fixture bytes only.
            Task.Run(async () => await running.WaitAsync(TimeSpan.FromSeconds(3))).GetAwaiter().GetResult();
            Assert(commands.SequenceEqual(new[] { "91000000", "90000030", "91000000", "90000030", "91000000", "90000030" }) &&
                   waits.SequenceEqual(writes.Take(5)),
                "Original recovery's six writes and five native TX deadlines continue even when the UI dispatcher is busy");
            return Task.CompletedTask;
        });

        int attempted = 0;
        Func<byte[], CancellationToken, Task<long>> failingWrite = (_, _) =>
            ++attempted == 3 ? Task.FromException<long>(new IOException("Fixture write failed")) : Task.FromResult(Stopwatch.GetTimestamp());
        Func<long, CancellationToken, Task> noWait = (_, token) => { token.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        bool failed = false;
        try { ((Task)recovery.Invoke(null, [failingWrite, noWait, CancellationToken.None])!).GetAwaiter().GetResult(); }
        catch (IOException) { failed = true; }
        Assert(failed && attempted == 3, "A failed recovery write propagates and cannot mark the remaining commands as complete");
        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();
        attempted = 0;
        cancelled = false;
        try { ((Task)recovery.Invoke(null, [failingWrite, noWait, alreadyCancelled.Token])!).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { cancelled = true; }
        Assert(cancelled && attempted == 0, "A cancelled recovery cannot send a new command");
    }
    private static void TestProductionResistanceChannelStability()
    {
        OnSettingsDispatcher(async () =>
        {
            var settings = new AppSettings();
            settings.Keysight.SettleDelayMs = 0;
            settings.Test.ResistanceMinimumSettleMs = 0;
            settings.Test.ResistanceSampleIntervalMs = 10;
            settings.Test.ResistanceStableSampleCount = 2; // Existing station setting.
            ResistanceStep[] steps = [new("R1", 1, 90, 110, "", ""),
                new("R2", 2, 90, 110, "", "")];
            var board = new FakeBoard();
            var visa = new FakeKeysightVisaService(true, 100);
            foreach (double value in new[] { 100d, 100d, 135d, 100d, 100d, 100d })
                visa.Measurements.Enqueue(value);

            using var engine = new TestEngine(board, visa, settings, new ProductionSettings());
            var published = new List<ResistanceResult>();
            var displayedFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var continueAfterDisplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<List<ResistanceResult>> run = engine.MeasureResistanceStepsAsync(steps, result =>
            {
                if (result.MeasurementStatus != "ĐANG ĐO")
                    published.Add(result);
            }, publishProductionChannel: async () =>
            {
                if (published.Count != 1) return;
                displayedFirst.TrySetResult();
                await continueAfterDisplay.Task;
            });
            try
            {
                await displayedFirst.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert(published[0] is { Channel: 1, IsStable: true, SampleCount: 6, ValueOhm: 100 } &&
                       board.ResistanceSteps.Count == 1,
                    "CH1 rejects the brief two-sample plateau and waits for presentation before routing CH2");
            }
            finally { continueAfterDisplay.TrySetResult(); }
            var results = await run;
            Assert(results.Count == 2 && results[1] is { Channel: 2, IsStable: true, SampleCount: 3 },
                "CH2 obtains its own three stable readings");

            var unstableBoard = new FakeBoard();
            var unstableVisa = new FakeKeysightVisaService(true, 100);
            settings.Test.ResistanceSampleIntervalMs = 50;
            settings.Test.ResistanceStabilityTimeoutMs = 100;
            for (int i = 0; i < 100; i++)
                unstableVisa.Measurements.Enqueue(i % 2 == 0 ? 100 : 135);
            using var unstableEngine = new TestEngine(unstableBoard, unstableVisa, settings, new ProductionSettings());
            var timedOut = await unstableEngine.MeasureResistanceStepsAsync(steps,
                publishProductionChannel: () => Task.CompletedTask);
            Assert(timedOut.Count == 1 && timedOut[0] is { IsStable: false, ValueOhm: null, MeasurementStatus: "UNSTABLE" } &&
                   unstableBoard.ResistanceSteps.Count == 1 && unstableBoard.ReleaseResistanceRouteCount == 1,
                "An unstable CH1 leaves CH2 unmeasured and releases the measurement route");
        });
    }

}
