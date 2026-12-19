namespace AudioAuditor.TrueHd.Verifier;

internal sealed class HiresTiming
{
    private int state, serial, counter;
    private uint timing, previousTiming;
    private long au, previousAu;
    private int output, previousOutput;
    public void Reset() { state = counter = 0; }
    public string? Update(long index, int samples, int outputTiming, bool present)
    {
        switch (state)
        {
            case 0: counter = 0; if (!present) state = 1; break;
            case >= 1 and <= 4: state = present ? 0 : state + 1; break;
            case 5:
                if (present) { state = 6; serial = 0; timing = 0; au = index; output = outputTiming; }
                else { state = 0; return "restart_header.invalid_hires_output_timing"; }
                break;
            case >= 6 and <= 10:
                if (present) { int bits = state - 6; state = state == 10 ? 6 : 11; serial += bits; timing = unchecked(timing << bits); }
                else if (state == 10) { state = 0; return "restart_header.invalid_hires_output_timing"; }
                else state++;
                break;
            case >= 11 and <= 15:
                if (present) { int bits = state - 10; state = state == 15 ? 6 : 11; timing = unchecked((timing << bits) + (1u << (bits - 1))); serial += bits; }
                else if (state == 15)
                {
                    counter = Math.Min(counter + 1, 3); state = 5;
                    if (counter >= 2 && unchecked(timing - previousTiming) != (unchecked((uint)(au - previousAu) * (uint)samples + (uint)previousOutput) >> 16))
                    { counter = 0; return "restart_header.invalid_hires_output_timing_sequence"; }
                    previousTiming = timing; previousAu = au; previousOutput = output;
                }
                else state++;
                break;
        }
        return null;
    }
}
