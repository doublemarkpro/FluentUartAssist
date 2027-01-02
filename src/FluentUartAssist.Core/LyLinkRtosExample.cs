using System.Text;

namespace FluentUartAssist.Core;

/// <summary>A synthetic single-core target. Feed complete @LY1 records through the normal parser.</summary>
public sealed class LyLinkRtosExample
{
    uint sequence = uint.MaxValue - 40;
    uint timestamp = uint.MaxValue - 30000;
    uint lost, batch;
    int tick;

    public void Step(LyLinkRtos capture, long nowMs, bool trace)
    {
        var text = new StringBuilder();
        if (tick % 5 == 0)
        {
            batch++;
            text.AppendLine(FormattableString.Invariant($"@LY1,B,{batch},6,{lost}"));
            void Task(uint id, int state, int priority, int bytes, string name) =>
                text.AppendLine(FormattableString.Invariant($"@LY1,T,{batch},{id},{state},{priority},{bytes},{name}"));
            Task(1, 1, 0, 588, "IDLE");
            Task(2, 2, 5, 344, "Control");
            Task(3, (batch % 3 == 0 ? 1 : 2), 3, 192, "Sensor");
            Task(4, 2, 2, 428, "Sensor");
            Task(5, 0, 1, 760, "Monitor");
            Task(6, 3, 1, 96, "Storage");
        }
        if (trace)
        {
            for (int cycle = 0; cycle < 10; cycle++)
            {
                if (tick % 25 == 0 && cycle == 6) { sequence = unchecked(sequence + 2); lost += 2; }
                int control = 1600 + ((tick + cycle) * 73 & 511);
                int sensor = cycle % 2 == 0 ? 3 : 4;
                text.AppendLine(FormattableString.Invariant($"@LY1,E,{sequence},{timestamp},2,{control},{sensor},2300,5,600,1"));
                sequence = unchecked(sequence + 4);
                timestamp = unchecked(timestamp + 10000);
            }
        }
        tick++;
        capture.Push(Encoding.ASCII.GetBytes(text.ToString()), nowMs);
    }
}
