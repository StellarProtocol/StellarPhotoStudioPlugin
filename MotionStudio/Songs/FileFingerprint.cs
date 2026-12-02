using System;
using System.IO;
using System.Security.Cryptography;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio.Songs;

// Content fingerprint = SHA-1 of every byte (lower-case hex), computed in the SAME read as the VMD peek: the peek reads
// through HashingStream, then the rest of the file is drained through it. WORKER THREAD only (a 13 MB dance ≈ 30 ms).
// PURE (unit-tested).
internal static class FileFingerprint
{
    /// <summary>(peek, sha1) for a .vmd (peek = Bad on a non-VMD file — never throws for bad data), (null, sha1) for music.
    /// Throws only on I/O errors (file gone / locked).</summary>
    public static (VmdPeekInfo? Info, string Sha1) Scan(string path, bool music)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        using var hs = new HashingStream(fs);
        var info = music ? null : VmdPeek.Scan(hs);
        hs.Drain();
        return (info, hs.Hex());
    }

    public static string Of(byte[] data) => Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();

    /// <summary>Read-only pass-through stream that hashes everything read from it.</summary>
    private sealed class HashingStream : Stream
    {
        private readonly Stream _inner;
        private readonly IncrementalHash _h = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        public HashingStream(Stream inner) => _inner = inner;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) _h.AppendData(buffer, offset, n);
            return n;
        }

        public void Drain()
        {
            var b = new byte[1 << 16];
            while (Read(b, 0, b.Length) > 0) { }
        }

        public string Hex() => Convert.ToHexString(_h.GetHashAndReset()).ToLowerInvariant();

        protected override void Dispose(bool disposing) { if (disposing) _h.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
