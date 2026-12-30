using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MotionStabilizer.Adaptive;

internal sealed class MotionEstimator
{
    public const int Width = 160, Height = 90;
    private const int Columns = 7, Rows = 5, BlockCount = Columns * Rows;
    private const int SearchX = 16, SearchY = 9;
    private static readonly (int X, int Y, int Offset, int Penalty)[] Candidates = BuildCandidates();
    private const int Samples = 16;
    private const double DeadZone = 21, FullSpeed = 125;
    private readonly byte[] _previous = new byte[Width * Height];
    private bool _hasFrame;
    private bool _largeChange;
    private bool _hasVelocity;
    private double _vx, _vy;

    public void Reset()
    {
        _hasFrame = false;
        _largeChange = false;
        _hasVelocity = false;
        Array.Clear(_previous);
    }

    public double Update(ReadOnlySpan<byte> luma, double seconds)
    {
        if (luma.Length != _previous.Length)
        {
            Reset();
            return 0;
        }

        if (_hasFrame && luma.SequenceEqual(_previous))
        {
            _hasVelocity = _largeChange = false;
            return 0;
        }

        double strength = 0;
        if (_hasFrame && seconds is >= 0.005 and <= 0.25)
            strength = Estimate(luma, seconds);
        else
            _hasVelocity = _largeChange = false;
        luma.CopyTo(_previous);
        _hasFrame = true;
        return strength;
    }

    private double Estimate(ReadOnlySpan<byte> current, double seconds)
    {
        int matched = 0, strongChanges = 0;
        double sumX = 0, sumY = 0, radial = 0, spin = 0, travel = 0;
        for (int row = 0; row < Rows; row++)
        for (int column = 0; column < Columns; column++)
        {
            int x = 20 + column * 20, y = 13 + row * 16;
            int start = (y - 3) * Width + x - 3;
            int min = 255, max = 0, delta = 0, distance = 0;
            for (int dy = 0; dy <= 6; dy += 2)
            for (int dx = 0; dx <= 6; dx += 2)
            {
                int offset = start + dy * Width + dx;
                int value = current[offset];
                min = Math.Min(min, value);
                max = Math.Max(max, value);
                int change = value - _previous[offset];
                delta += change;
                distance += Math.Abs(change);
            }

            if (max - min < 14 || distance < 5 * Samples || distance - Math.Abs(delta) < 2 * Samples)
                continue;
            if (distance >= 15 * Samples)
                strongChanges++;

            var (mx, my) = Match(current, start, distance);
            if (mx == 0 && my == 0)
                continue;

            matched++;
            sumX += mx;
            sumY += my;
            travel += Math.Sqrt(mx * mx + my * my);
            int rx = x - Width / 2, ry = y - Height / 2;
            double radius = Math.Sqrt(rx * rx + ry * ry);
            if (radius > 0)
            {
                radial += (mx * rx + my * ry) / radius;
                spin += (my * rx - mx * ry) / radius;
            }
        }

        double pan = Math.Sqrt(sumX * sumX + sumY * sumY);
        double zoomOrRoll = Math.Sqrt(radial * radial + spin * spin);
        double coherent = Math.Max(pan, zoomOrRoll);
        if (matched < BlockCount / 3 || coherent < travel * 0.6)
        {
            bool widespread = strongChanges >= BlockCount * 2 / 3;
            double fallback = widespread && _largeChange ? 0.8 : 0;
            _largeChange = widespread;
            _hasVelocity = false;
            return fallback;
        }

        _largeChange = false;
        double speed = coherent / (matched * seconds);
        double vx = sumX / (matched * seconds), vy = sumY / (matched * seconds);
        double ax = (vx - _vx) / seconds, ay = (vy - _vy) / seconds;
        double acceleration = _hasVelocity ? Math.Sqrt(ax * ax + ay * ay) : 0;
        _vx = vx;
        _vy = vy;
        _hasVelocity = true;

        double level = Math.Clamp((speed - DeadZone) / (FullSpeed - DeadZone), 0, 1);
        double boost = Math.Clamp((acceleration - 350) / 1200, 0, 1);
        return Math.Min(1, level + Math.Min(level, 0.18 * boost));
    }

    private static (int, int, int, int)[] BuildCandidates()
    {
        var offsets = new (int, int, int, int)[(2 * SearchX + 1) * (2 * SearchY + 1) - 1];
        int k = 0;
        for (int j = 0; j <= 2 * SearchY; j++)
        for (int i = 0; i <= 2 * SearchX; i++)
        {
            int dy = CenterOut(j), dx = CenterOut(i);
            if (i != 0 || j != 0)
                offsets[k++] = (dx, dy, -dy * Width - dx, 3 * (Math.Abs(dx) + Math.Abs(dy)));
        }
        return offsets;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ReadBlock(ReadOnlySpan<byte> pixels, int start)
    {
        var rows = pixels.Slice(start - 1, 6 * Width + 8);
        var a = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(rows),
            BinaryPrimitives.ReadUInt64LittleEndian(rows[(2 * Width)..]));
        var b = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(rows[(4 * Width)..]),
            BinaryPrimitives.ReadUInt64LittleEndian(rows[(6 * Width)..]));
        return Sse2.PackUnsignedSaturate(Sse2.ShiftRightLogical(a.AsUInt16(), 8).AsInt16(),
            Sse2.ShiftRightLogical(b.AsUInt16(), 8).AsInt16());
    }

    private (int X, int Y) Match(ReadOnlySpan<byte> current, int start, int distance)
    {
        int best = distance * 2 / 3;
        int mx = 0, my = 0;
        var block = Sse2.IsSupported ? ReadBlock(current, start) : default;
        foreach (var (dx, dy, delta, penalty) in Candidates)
        {
            if (penalty >= best) continue;
            int offset = start + delta;
            int error = penalty;
            if (Sse2.IsSupported)
            {
                var sums = Sse2.SumAbsoluteDifferences(block, ReadBlock(_previous, offset)).AsInt32();
                error += sums.GetElement(0) + sums.GetElement(2);
            }
            else
            {
                for (int row = 0; row <= 6 * Width; row += 2 * Width)
                {
                    int a = start + row, b = offset + row;
                    error += Math.Abs(current[a] - _previous[b])
                           + Math.Abs(current[a + 2] - _previous[b + 2])
                           + Math.Abs(current[a + 4] - _previous[b + 4])
                           + Math.Abs(current[a + 6] - _previous[b + 6]);
                    if (error >= best) break;
                }
            }
            if (error >= best)
                continue;
            best = error;
            mx = dx;
            my = dy;
            if (best == penalty)
                return (mx, my);
        }
        return (mx, my);
    }

    private static int CenterOut(int index) => index % 2 == 0 ? index / 2 : -(index + 1) / 2;
}
