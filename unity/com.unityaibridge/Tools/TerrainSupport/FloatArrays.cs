#nullable enable

using System;

namespace UnityAiBridge.Tools
{
    /// <summary>Comparing the big arrays that a tool copies from a terrain before it calculates, to see whether someone has changed them since.</summary>
    internal static class FloatArrays
    {
        /// <summary>True when both arrays have the same shape and the same numbers. In chunks: a map of 2049 samples would be boxed a million times by an enumerator.</summary>
        public static bool Same(Array a, Array b)
        {
            if (a.Rank != b.Rank || a.Length != b.Length)
            {
                return false;
            }

            for (var i = 0; i < a.Rank; i++)
            {
                if (a.GetLength(i) != b.GetLength(i))
                {
                    return false;
                }
            }

            return HasPart(a, 0, b);
        }

        /// <summary>True when the numbers of <paramref name="part"/> are in <paramref name="whole"/> one after the other, from a place on.</summary>
        public static bool HasPart(Array whole, int offset, Array part)
        {
            const int Chunk = 1 << 14;
            if (offset + part.Length > whole.Length)
            {
                return false;
            }

            var x = new float[Chunk];
            var y = new float[Chunk];
            for (var start = 0; start < part.Length; start += Chunk)
            {
                var count = Math.Min(Chunk, part.Length - start);
                Buffer.BlockCopy(whole, (offset + start) * sizeof(float), x, 0, count * sizeof(float));
                Buffer.BlockCopy(part, start * sizeof(float), y, 0, count * sizeof(float));
                for (var i = 0; i < count; i++)
                {
                    if (x[i] != y[i])
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }
}
