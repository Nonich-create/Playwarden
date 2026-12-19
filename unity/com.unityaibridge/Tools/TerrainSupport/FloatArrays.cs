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
            const int Chunk = 1 << 14;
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

            var x = new float[Chunk];
            var y = new float[Chunk];
            for (var start = 0; start < a.Length; start += Chunk)
            {
                var count = Math.Min(Chunk, a.Length - start);
                Buffer.BlockCopy(a, start * sizeof(float), x, 0, count * sizeof(float));
                Buffer.BlockCopy(b, start * sizeof(float), y, 0, count * sizeof(float));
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
