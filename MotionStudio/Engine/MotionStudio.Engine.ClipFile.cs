using System;
using System.IO;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — offline clip round-trip: `clipsave` (game clip blob → file, for an offline tool to learn the layout),
// `phashcheck` (our C# PerfectHash vs a real clip's seed table) and `clipfile` (offline-built blob → custom named clip).
// Blobs are position-independent (every BlobArray/BlobPtr offset is relative to its own field), so the raw root bytes
// (no 32-byte header) are the whole file format; BlobAssetReference.Create writes a fresh header around them.
//
// PerfectHash (ECS-Animation-Rukhanka.md "Sampling internals", GetBoneIndexByHash 0xCCF840), Hash128 as 4 LE uint32
// x,y,z,w: h0 = 0x7AA07CD3 − 0x4B6D40EB·x + 0xD37220E3·y + 0x7AA2C2BD·z − 0x1E943763·w (uint wraparound);
// e = seed[h0 % n]; idx = e.x <= 0 ? −1−e.x : (int)((uint)(((long)h0·e.y) % e.x) % n). Variants below exist because
// the disassembly doesn't settle whether h0 is sign- or zero-extended into the long multiply.
internal sealed partial class MotionStudio
{
    // ── clipsave <name> <path> [force] ────────────────────────────────────────────────────────────────────────────

    // ── phashcheck <name> [force] ─────────────────────────────────────────────────────────────────────────────────

    // ── clipfile <path> <name> [nophash] ──────────────────────────────────────────────────────────────────────────
}
