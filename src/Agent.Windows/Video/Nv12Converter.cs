namespace AvantRD.Agent.Windows.Video;

// BGRX (32-bit screen pixels) -> NV12 (what the H.264 encoder takes). BT.601, limited range.
// Prototype: CPU conversion. Moves to the GPU together with the hardware encoder later.
internal static unsafe class Nv12Converter
{
    public static void FromBgrx(IntPtr source, int sourceStride, IntPtr destination, int width, int height)
    {
        var src = (nint)source;
        var dst = (nint)destination;
        var uvOffset = width * height;

        // Two rows per step: they share one row of U/V values.
        Parallel.For(0, height / 2, row =>
        {
            var y0 = row * 2;
            var s0 = (byte*)(src + (nint)y0 * sourceStride);
            var s1 = s0 + sourceStride;
            var d0 = (byte*)(dst + (nint)y0 * width);
            var d1 = d0 + width;
            var uv = (byte*)(dst + uvOffset + (nint)row * width);

            for (var x = 0; x < width; x += 2)
            {
                int b0 = s0[0], g0 = s0[1], r0 = s0[2];
                int b1 = s0[4], g1 = s0[5], r1 = s0[6];
                int b2 = s1[0], g2 = s1[1], r2 = s1[2];
                int b3 = s1[4], g3 = s1[5], r3 = s1[6];

                d0[0] = Luma(r0, g0, b0);
                d0[1] = Luma(r1, g1, b1);
                d1[0] = Luma(r2, g2, b2);
                d1[1] = Luma(r3, g3, b3);

                var r = (r0 + r1 + r2 + r3 + 2) >> 2;
                var g = (g0 + g1 + g2 + g3 + 2) >> 2;
                var b = (b0 + b1 + b2 + b3 + 2) >> 2;
                uv[0] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                uv[1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);

                s0 += 8;
                s1 += 8;
                d0 += 2;
                d1 += 2;
                uv += 2;
            }
        });
    }

    private static byte Luma(int r, int g, int b) => (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
}
