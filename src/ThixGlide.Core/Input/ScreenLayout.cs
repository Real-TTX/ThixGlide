using ThixGlide.Core.Models;

namespace ThixGlide.Core.Input;

/// <summary>A rectangle of the desktop in the coordinates of the system (pixels on Windows, points on macOS); Right and Bottom are outside.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;
}

/// <summary>Where the pointer left a desktop: the edge and how far along it (0 = top / left, 1 = bottom / right).</summary>
public readonly record struct EdgeCrossing(ScreenEdge Edge, double Fraction);

/// <summary>
/// The screens of one computer and the rules of its edges – pure arithmetic, tested. The edges that lead to another computer are the edges of the
/// whole desktop (the rectangle around every screen): the pointer glides over at the far right of the rightmost screen, never between two screens
/// of the same computer. A position along an edge travels as a fraction of that edge, so screens of any size meet.
/// </summary>
public sealed record ScreenLayout(IReadOnlyList<ScreenRect> Screens)
{
    /// <summary>A single 1920 × 1080 screen (tests, a system that cannot tell).</summary>
    public static ScreenLayout Default { get; } = new([new ScreenRect(0, 0, 1920, 1080)]);

    public ScreenRect Bounds
    {
        get
        {
            if (Screens.Count == 0)
            {
                return Default.Screens[0];
            }

            var left = Screens.Min(screen => screen.X);
            var top = Screens.Min(screen => screen.Y);
            return new ScreenRect(left, top, Screens.Max(screen => screen.Right) - left, Screens.Max(screen => screen.Bottom) - top);
        }
    }

    public bool Contains(int x, int y) => Screens.Any(screen => screen.Contains(x, y));

    /// <summary>The nearest point that lies on a screen.</summary>
    public (int X, int Y) Clamp(int x, int y)
    {
        if (Contains(x, y) || Screens.Count == 0)
        {
            return Screens.Count == 0 ? (Math.Clamp(x, 0, 1919), Math.Clamp(y, 0, 1079)) : (x, y);
        }

        var best = (X: x, Y: y);
        var bestDistance = long.MaxValue;
        foreach (var screen in Screens)
        {
            var cx = Math.Clamp(x, screen.X, screen.Right - 1);
            var cy = Math.Clamp(y, screen.Y, screen.Bottom - 1);
            var distance = (long)(cx - x) * (cx - x) + (long)(cy - y) * (cy - y);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = (cx, cy);
            }
        }

        return best;
    }

    /// <summary>
    /// The edge of the desktop a pointer at (x, y) presses against – it is on the outermost row or column of pixels – or null. The corners
    /// (<paramref name="cornerSize"/> pixels from the ends of an edge) do not count: the hot corners of the system stay usable.
    /// </summary>
    public EdgeCrossing? EdgeAt(int x, int y, int cornerSize = 0)
    {
        var bounds = Bounds;
        if (x <= bounds.X)
        {
            return Crossing(ScreenEdge.Left, y - bounds.Y, bounds.Height, cornerSize);
        }

        if (x >= bounds.Right - 1)
        {
            return Crossing(ScreenEdge.Right, y - bounds.Y, bounds.Height, cornerSize);
        }

        if (y <= bounds.Y)
        {
            return Crossing(ScreenEdge.Top, x - bounds.X, bounds.Width, cornerSize);
        }

        if (y >= bounds.Bottom - 1)
        {
            return Crossing(ScreenEdge.Bottom, x - bounds.X, bounds.Width, cornerSize);
        }

        return null;
    }

    /// <summary>
    /// A move of the pointer from (x, y) by (dx, dy) on a computer the mouse glided to: the new point on its screens, and the edge it went past
    /// (null while it stays on this desktop; into a gap between screens it only stops).
    /// </summary>
    public ((int X, int Y) Point, EdgeCrossing? Left) Move(int x, int y, int dx, int dy, int cornerSize = 0)
    {
        var bounds = Bounds;
        var nx = x + dx;
        var ny = y + dy;
        EdgeCrossing? left = null;
        if (nx < bounds.X)
        {
            left = Crossing(ScreenEdge.Left, Math.Clamp(ny, bounds.Y, bounds.Bottom - 1) - bounds.Y, bounds.Height, cornerSize);
        }
        else if (nx >= bounds.Right)
        {
            left = Crossing(ScreenEdge.Right, Math.Clamp(ny, bounds.Y, bounds.Bottom - 1) - bounds.Y, bounds.Height, cornerSize);
        }
        else if (ny < bounds.Y)
        {
            left = Crossing(ScreenEdge.Top, Math.Clamp(nx, bounds.X, bounds.Right - 1) - bounds.X, bounds.Width, cornerSize);
        }
        else if (ny >= bounds.Bottom)
        {
            left = Crossing(ScreenEdge.Bottom, Math.Clamp(nx, bounds.X, bounds.Right - 1) - bounds.X, bounds.Width, cornerSize);
        }

        return (Clamp(nx, ny), left);
    }

    /// <summary>
    /// The point where the pointer comes in through an edge of this desktop, at a fraction of it – two pixels inside, on a screen (so it does not
    /// glide back at once).
    /// </summary>
    public (int X, int Y) EntryPoint(ScreenEdge edge, double fraction)
    {
        var bounds = Bounds;
        fraction = double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0.5;
        var along = (int)Math.Round(fraction * ((edge is ScreenEdge.Left or ScreenEdge.Right ? bounds.Height : bounds.Width) - 1));
        var (x, y) = edge switch
        {
            ScreenEdge.Left => (bounds.X + 2, bounds.Y + along),
            ScreenEdge.Right => (bounds.Right - 3, bounds.Y + along),
            ScreenEdge.Top => (bounds.X + along, bounds.Y + 2),
            _ => (bounds.X + along, bounds.Bottom - 3),
        };

        // with screens of different sizes the point may lie in a gap: the nearest screen, as far in as the edge allows
        return Clamp(x, y);
    }

    /// <summary>The middle of the first screen: where the pointer of this computer waits while the mouse is elsewhere.</summary>
    public (int X, int Y) ParkingPoint
    {
        get
        {
            var screen = Screens.Count > 0 ? Screens[0] : Default.Screens[0];
            return (screen.X + screen.Width / 2, screen.Y + screen.Height / 2);
        }
    }

    public static ScreenEdge Opposite(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        _ => ScreenEdge.Top,
    };

    private static EdgeCrossing? Crossing(ScreenEdge edge, int along, int length, int cornerSize)
    {
        if (length <= 1)
        {
            return new EdgeCrossing(edge, 0.5);
        }

        if (cornerSize > 0 && (along < cornerSize || along > length - 1 - cornerSize))
        {
            return null;
        }

        return new EdgeCrossing(edge, Math.Clamp(along / (double)(length - 1), 0, 1));
    }
}
