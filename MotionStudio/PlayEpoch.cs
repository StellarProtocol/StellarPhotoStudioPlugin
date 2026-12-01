namespace Stellar.PhotoStudio;

// Motion Studio — Stop is authoritative. Anything that starts or changes a dancer's clip LATER than the click that asked
// for it (a VMD conversion finishing on the worker and posted to the main thread, a hot-swap conversion, the count-in
// reaching 0) takes a token when it is queued and drops itself if a Stop / Cancel / logout bumped the epoch since.
// Pure (unit-tested: PlayEpochTests).
internal sealed class PlayEpoch
{
    public int Value { get; private set; }

    // unchecked: wraps after 2^32 bumps, harmless (a token that old belongs to nothing still queued).
    public int Bump() => Value = unchecked(Value + 1);

    public bool IsCurrent(int token) => token == Value;
}
