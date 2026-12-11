using System;
using System.IO;

namespace ZombieArmyVR_TrueGear;

/// <summary>Pure layout/angle math. No game-specific worn-device offset is assumed.</summary>
internal static class DirectionMath
{
    internal static float Normalize(float angle)
    {
        if (!float.IsFinite(angle)) throw new ArgumentOutOfRangeException(nameof(angle));
        float normalized = (float)(((double)angle % 360.0 + 360.0) % 360.0);
        return normalized >= 360f ? 0f : normalized;
    }

    internal static int Sector(float angle) => (int)Math.Floor((Normalize(angle) + 22.5) / 45.0) % 8;

    internal static int RotateShakeIndex(int point, int steps)
    {
        if (steps < 0 || steps > 7) throw new ArgumentOutOfRangeException(nameof(steps));
        if (!((point >= 0 && point <= 19) || (point >= 100 && point <= 119)))
            throw new InvalidDataException("Invalid Shake point: " + point);
        bool back = point >= 100;
        int local = back ? point - 100 : point;
        int row = local / 4;
        int column = local % 4;
        int ring = back ? 4 + column : 3 - column;
        ring = (ring + steps) % 8;
        return ring < 4 ? row * 4 + 3 - ring : 100 + row * 4 + ring - 4;
    }

    // Inputs are the same-entry camera horizontal forward and a proven source-side vector.
    // A contact normal is already a vector; only a source world position needs subtraction.
    internal static float? CameraBearing(float forwardX, float forwardZ, float sourceX, float sourceZ)
    {
        if (!float.IsFinite(forwardX) || !float.IsFinite(forwardZ) || !float.IsFinite(sourceX) || !float.IsFinite(sourceZ)) return null;
        double forwardLength = (double)forwardX * forwardX + (double)forwardZ * forwardZ;
        double sourceLength = (double)sourceX * sourceX + (double)sourceZ * sourceZ;
        if (forwardLength <= 1e-12 || sourceLength <= 1e-12) return null;
        double dot = (double)forwardX * sourceX + (double)forwardZ * sourceZ;
        double left = (double)forwardX * sourceZ - (double)forwardZ * sourceX;
        return Normalize((float)(Math.Atan2(left, dot) * 180.0 / Math.PI));
    }
}
