// Port of the projections of libavfilter/vf_v360.c (LGPL-2.1-or-later), translated with a script.
#pragma warning disable IDE0055
using System.Runtime.CompilerServices;

namespace SharpFF.Filter;

/// <summary>Conversions between positions in the picture formats and directions (right, down, forward) for <see cref="V360Filter"/>.
/// XToXyz: output pixel to vector, result 0 = outside of the picture. XyzToX: vector to a window of 4x4 input samples and the position (du, dv) in it.</summary>
internal sealed class V360Projections
{
    // faces of cube maps, directions, rotations
    private const int TopLeft = 0, TopMiddle = 1, TopRight = 2, BottomLeft = 3, BottomMiddle = 4, BottomRight = 5;
    private const int Right = 0, Left = 1, Up = 2, Down = 3, Front = 4, Back = 5;
    private const int Rot0 = 0, Rot90 = 1, Rot180 = 2, Rot270 = 3;

    internal readonly int[] _inCubemapFaceOrder = new int[6], _inCubemapFaceRotation = new int[6], _outCubemapDirectionOrder = new int[6], _outCubemapFaceRotation = new int[6];
    internal readonly float[] _flatRange = new float[2], _iflatRange = new float[2];
    internal float _inPad, _outPad, _hFov, _vFov, _ihFov, _ivFov;
    internal int _finPad, _foutPad;

    private static int Clip(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;
    private static float ClipF(float v, float lo, float hi) => Math.Min(Math.Max(v, lo), hi);
    private static int Sign(float v) => v > 0 ? 1 : -1;
    private static int ToInt(float v) => v is >= -2147483648f and < 2147483648f ? (int)v : int.MinValue;
    private static int Floor(float v) => ToInt(MathF.Floor(v));
    private static int Ceil(float v) => ToInt(MathF.Ceiling(v));
    private static int Round(float v) => ToInt(MathF.Round(v));
    private static float Hypot(float a, float b) => (float)Math.Sqrt((double)a * a + (double)b * b);
    private static float Scale(float x, float s) => (0.5f * x + 0.5f) * (s - 1f);
    private static float Rescale(int x, float s) => (2f * x + 1f) / s - 1f;

    private static int Mod(int a, int b)
    {
        int r = a % b;
        return r < 0 ? r + b : r;
    }

    private static void Window(Span<short> us, Span<short> vs, int ui, int vi, int width, int height)
    {
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
            {
                us[i * 4 + j] = (short)Clip(ui + j - 1, 0, width - 1);
                vs[i * 4 + j] = (short)Clip(vi + i - 1, 0, height - 1);
            }
    }

    private int Reflecty(int y, int h)
    {
        if (y < 0)
        {
            y = -y;
        }
        else if (y >= h)
        {
            y = 2 * h - 1 - y;
        }

        return Clip(y, 0, h - 1);
    }

    private int Ereflectx(int x, int y, int w, int h)
    {
        if (y < 0 || y >= h)
            x += w / 2;

        return Mod(x, w);
    }

    private int Reflectx(int x, int y, int w, int h)
    {
        if (y < 0 || y >= h)
            return Clip(w - 1 - x, 0, w - 1);

        return Mod(x, w);
    }

    private void RotateCubeFace(ref float uf, ref float vf, int rotation)
    {
        float tmp;

        switch (rotation)
        {
        case Rot0:
            break;
        case Rot90:
            tmp = uf;
            uf = -vf;
            vf = tmp;
            break;
        case Rot180:
            uf = -uf;
            vf = -vf;
            break;
        case Rot270:
            tmp = -uf;
            uf = vf;
            vf = tmp;
            break;
        default:
            throw new InvalidOperationException();
        }
    }

    private void RotateCubeFaceInverse(ref float uf, ref float vf, int rotation)
    {
        float tmp;

        switch (rotation)
        {
        case Rot0:
            break;
        case Rot90:
            tmp = -uf;
            uf = vf;
            vf = tmp;
            break;
        case Rot180:
            uf = -uf;
            vf = -vf;
            break;
        case Rot270:
            tmp = uf;
            uf = -vf;
            vf = tmp;
            break;
        default:
            throw new InvalidOperationException();
        }
    }

    private void OffsetVector(Span<float> vec, float hOffset, float vOffset)
    {
        vec[0] += hOffset;
        vec[1] += vOffset;
    }

    private void NormalizeVector(Span<float> vec)
    {
        float norm = MathF.Sqrt(vec[0] * vec[0] + vec[1] * vec[1] + vec[2] * vec[2]);

        vec[0] /= norm;
        vec[1] /= norm;
        vec[2] /= norm;
    }

    internal void CubeToXyz(float uf, float vf, int face, Span<float> vec, float scalew, float scaleh)
    {
        int direction = _outCubemapDirectionOrder[face];
        float lX, lY, lZ;

        uf /= scalew;
        vf /= scaleh;

        RotateCubeFaceInverse(ref uf, ref vf, _outCubemapFaceRotation[face]);

        switch (direction)
        {
        case Right:
            lX = 1f;
            lY = vf;
            lZ = -uf;
            break;
        case Left:
            lX = -1f;
            lY = vf;
            lZ = uf;
            break;
        case Up:
            lX = uf;
            lY = -1f;
            lZ = vf;
            break;
        case Down:
            lX = uf;
            lY = 1f;
            lZ = -vf;
            break;
        case Front:
            lX = uf;
            lY = vf;
            lZ = 1f;
            break;
        case Back:
            lX = -uf;
            lY = vf;
            lZ = -1f;
            break;
        default:
            throw new InvalidOperationException();
        }

        vec[0] = lX;
        vec[1] = lY;
        vec[2] = lZ;
    }

    internal void XyzToCube(ReadOnlySpan<float> vec, ref float uf, ref float vf, ref int direction)
    {
        float phi = MathF.Atan2(vec[0], vec[2]);
        float theta = MathF.Asin(vec[1]);
        float phiNorm, thetaThreshold;
        int face = 0;

        if (phi >= -(Math.PI / 4) && phi < (Math.PI / 4))
        {
            direction = Front;
            phiNorm = phi;
        }
        else if (phi >= -((Math.PI / 2) + (Math.PI / 4)) && phi < -(Math.PI / 4))
        {
            direction = Left;
            phiNorm = (float)(phi + (Math.PI / 2));
        }
        else if (phi >= (Math.PI / 4) && phi < (Math.PI / 2) + (Math.PI / 4))
        {
            direction = Right;
            phiNorm = (float)(phi - (Math.PI / 2));
        }
        else
        {
            direction = Back;
            phiNorm = (float)(phi + ((phi > 0f) ? -Math.PI : Math.PI));
        }

        thetaThreshold = MathF.Atan(MathF.Cos(phiNorm));
        if (theta > thetaThreshold)
        {
            direction = Down;
        }
        else if (theta < -thetaThreshold)
        {
            direction = Up;
        }

        switch (direction)
        {
        case Right:
            uf = -vec[2] / vec[0];
            vf = vec[1] / vec[0];
            break;
        case Left:
            uf = -vec[2] / vec[0];
            vf = -vec[1] / vec[0];
            break;
        case Up:
            uf = -vec[0] / vec[1];
            vf = -vec[2] / vec[1];
            break;
        case Down:
            uf = vec[0] / vec[1];
            vf = -vec[2] / vec[1];
            break;
        case Front:
            uf = vec[0] / vec[2];
            vf = vec[1] / vec[2];
            break;
        case Back:
            uf = vec[0] / vec[2];
            vf = -vec[1] / vec[2];
            break;
        default:
            throw new InvalidOperationException();
        }

        face = _inCubemapFaceOrder[direction];
        RotateCubeFace(ref uf, ref vf, _inCubemapFaceRotation[face]);
    }

    private void ProcessCubeCoordinates(float uf, float vf, int direction, ref float newUf, ref float newVf, ref int face)
    {
        face = _inCubemapFaceOrder[direction];
        RotateCubeFaceInverse(ref uf, ref vf, _inCubemapFaceRotation[face]);

        if ((uf < -1f || uf >= 1f) && (vf < -1f || vf >= 1f))
        {
            // There are no pixels to use in this case
            newUf = uf;
            newVf = vf;
        }
        else if (uf < -1f)
        {
            uf += 2f;
            switch (direction)
            {
            case Right:
                direction = Front;
                newUf = uf;
                newVf = vf;
                break;
            case Left:
                direction = Back;
                newUf = uf;
                newVf = vf;
                break;
            case Up:
                direction = Left;
                newUf = vf;
                newVf = -uf;
                break;
            case Down:
                direction = Left;
                newUf = -vf;
                newVf = uf;
                break;
            case Front:
                direction = Left;
                newUf = uf;
                newVf = vf;
                break;
            case Back:
                direction = Right;
                newUf = uf;
                newVf = vf;
                break;
            default:
            throw new InvalidOperationException();
            }
        }
        else if (uf >= 1f)
        {
            uf -= 2f;
            switch (direction)
            {
            case Right:
                direction = Back;
                newUf = uf;
                newVf = vf;
                break;
            case Left:
                direction = Front;
                newUf = uf;
                newVf = vf;
                break;
            case Up:
                direction = Right;
                newUf = -vf;
                newVf = uf;
                break;
            case Down:
                direction = Right;
                newUf = vf;
                newVf = -uf;
                break;
            case Front:
                direction = Right;
                newUf = uf;
                newVf = vf;
                break;
            case Back:
                direction = Left;
                newUf = uf;
                newVf = vf;
                break;
            default:
            throw new InvalidOperationException();
            }
        }
        else if (vf < -1f)
        {
            vf += 2f;
            switch (direction)
            {
            case Right:
                direction = Up;
                newUf = vf;
                newVf = -uf;
                break;
            case Left:
                direction = Up;
                newUf = -vf;
                newVf = uf;
                break;
            case Up:
                direction = Back;
                newUf = -uf;
                newVf = -vf;
                break;
            case Down:
                direction = Front;
                newUf = uf;
                newVf = vf;
                break;
            case Front:
                direction = Up;
                newUf = uf;
                newVf = vf;
                break;
            case Back:
                direction = Up;
                newUf = -uf;
                newVf = -vf;
                break;
            default:
            throw new InvalidOperationException();
            }
        }
        else if (vf >= 1f)
        {
            vf -= 2f;
            switch (direction)
            {
            case Right:
                direction = Down;
                newUf = -vf;
                newVf = uf;
                break;
            case Left:
                direction = Down;
                newUf = vf;
                newVf = -uf;
                break;
            case Up:
                direction = Front;
                newUf = uf;
                newVf = vf;
                break;
            case Down:
                direction = Back;
                newUf = -uf;
                newVf = -vf;
                break;
            case Front:
                direction = Down;
                newUf = uf;
                newVf = vf;
                break;
            case Back:
                direction = Down;
                newUf = -uf;
                newVf = -vf;
                break;
            default:
            throw new InvalidOperationException();
            }
        }
        else
        {
            // Inside cube face
            newUf = uf;
            newVf = vf;
        }

        face = _inCubemapFaceOrder[direction];
        RotateCubeFace(ref newUf, ref newVf, _inCubemapFaceRotation[face]);
    }

    internal int Cube3x2ToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float scalew = _foutPad > 0 ? 1f - _foutPad / (width / 3f) : 1f - _outPad;
        float scaleh = _foutPad > 0 ? 1f - _foutPad / (height / 2f) : 1f - _outPad;

        float ew = width / 3f;
        float eh = height / 2f;

        int uFace = Floor(i / ew);
        int vFace = Floor(j / eh);
        int face = uFace + 3 * vFace;

        int uShift = Ceil(ew * uFace);
        int vShift = Ceil(eh * vFace);
        int ewi = Ceil(ew * (uFace + 1)) - uShift;
        int ehi = Ceil(eh * (vFace + 1)) - vShift;

        float uf = Rescale(i - uShift, ewi);
        float vf = Rescale(j - vShift, ehi);

        CubeToXyz(uf, vf, face, vec, scalew, scaleh);

        return 1;
    }

    internal int XyzToCube3x2(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float scalew = _finPad > 0 ? 1f - _finPad / (width / 3f) : 1f - _inPad;
        float scaleh = _finPad > 0 ? 1f - _finPad / (height / 2f) : 1f - _inPad;
        float ew = width / 3f;
        float eh = height / 2f;
        float uf = 0f, vf = 0f;
        int ui, vi;
        int ewi, ehi;
        int direction = 0, face;
        int uFace, vFace;

        XyzToCube(vec, ref uf, ref vf, ref direction);

        uf *= scalew;
        vf *= scaleh;

        face = _inCubemapFaceOrder[direction];
        uFace = face % 3;
        vFace = face / 3;
        ewi = Ceil(ew * (uFace + 1)) - Ceil(ew * uFace);
        ehi = Ceil(eh * (vFace + 1)) - Ceil(eh * vFace);

        uf = 0.5f * ewi * (uf + 1f) - 0.5f;
        vf = 0.5f * ehi * (vf + 1f) - 0.5f;

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                int newUi = ui + j - 1;
                int newVi = vi + i - 1;
                int uShift, vShift;
                int newEwi, newEhi;

                if (newUi >= 0 && newUi < ewi && newVi >= 0 && newVi < ehi)
                {
                    face = _inCubemapFaceOrder[direction];

                    uFace = face % 3;
                    vFace = face / 3;
                    uShift = Ceil(ew * uFace);
                    vShift = Ceil(eh * vFace);
                }
                else
                {
                    uf = 2f * newUi / ewi - 1f;
                    vf = 2f * newVi / ehi - 1f;

                    uf /= scalew;
                    vf /= scaleh;

                    ProcessCubeCoordinates(uf, vf, direction, ref uf, ref vf, ref face);

                    uf *= scalew;
                    vf *= scaleh;

                    uFace = face % 3;
                    vFace = face / 3;
                    uShift = Ceil(ew * uFace);
                    vShift = Ceil(eh * vFace);
                    newEwi = Ceil(ew * (uFace + 1)) - uShift;
                    newEhi = Ceil(eh * (vFace + 1)) - vShift;

                    newUi = Clip(Round(0.5f * newEwi * (uf + 1f)), 0, newEwi - 1);
                    newVi = Clip(Round(0.5f * newEhi * (vf + 1f)), 0, newEhi - 1);
                }

                us[i * 4 + j] = (short)(uShift + newUi);
                vs[i * 4 + j] = (short)(vShift + newVi);
            }
        }

        return 1;
    }

    internal int Cube1x6ToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float scalew = _foutPad > 0 ? 1f - (float)(_foutPad) / width : 1f - _outPad;
        float scaleh = _foutPad > 0 ? 1f - _foutPad / (height / 6f) : 1f - _outPad;

        float ew = width;
        float eh = height / 6f;

        int face = Floor(j / eh);

        int vShift = Ceil(eh * face);
        int ehi = Ceil(eh * (face + 1)) - vShift;

        float uf = Rescale(i, ew);
        float vf = Rescale(j - vShift, ehi);

        CubeToXyz(uf, vf, face, vec, scalew, scaleh);

        return 1;
    }

    internal int Cube6x1ToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float scalew = _foutPad > 0 ? 1f - _foutPad / (width / 6f) : 1f - _outPad;
        float scaleh = _foutPad > 0 ? 1f - (float)(_foutPad) / height : 1f - _outPad;

        float ew = width / 6f;
        float eh = height;

        int face = Floor(i / ew);

        int uShift = Ceil(ew * face);
        int ewi = Ceil(ew * (face + 1)) - uShift;

        float uf = Rescale(i - uShift, ewi);
        float vf = Rescale(j, eh);

        CubeToXyz(uf, vf, face, vec, scalew, scaleh);

        return 1;
    }

    internal int XyzToCube1x6(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float scalew = _finPad > 0 ? 1f - (float)(_finPad) / width : 1f - _inPad;
        float scaleh = _finPad > 0 ? 1f - _finPad / (height / 6f) : 1f - _inPad;
        float eh = height / 6f;
        int ewi = width;
        float uf = 0f, vf = 0f;
        int ui, vi;
        int ehi;
        int direction = 0, face;

        XyzToCube(vec, ref uf, ref vf, ref direction);

        uf *= scalew;
        vf *= scaleh;

        face = _inCubemapFaceOrder[direction];
        ehi = Ceil(eh * (face + 1)) - Ceil(eh * face);

        uf = 0.5f * ewi * (uf + 1f) - 0.5f;
        vf = 0.5f * ehi * (vf + 1f) - 0.5f;

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                int newUi = ui + j - 1;
                int newVi = vi + i - 1;
                int vShift;
                int newEhi;

                if (newUi >= 0 && newUi < ewi && newVi >= 0 && newVi < ehi)
                {
                    face = _inCubemapFaceOrder[direction];

                    vShift = Ceil(eh * face);
                }
                else
                {
                    uf = 2f * newUi / ewi - 1f;
                    vf = 2f * newVi / ehi - 1f;

                    uf /= scalew;
                    vf /= scaleh;

                    ProcessCubeCoordinates(uf, vf, direction, ref uf, ref vf, ref face);

                    uf *= scalew;
                    vf *= scaleh;

                    vShift = Ceil(eh * face);
                    newEhi = Ceil(eh * (face + 1)) - vShift;

                    newUi = Clip(Round(0.5f * ewi * (uf + 1f)), 0, ewi - 1);
                    newVi = Clip(Round(0.5f * newEhi * (vf + 1f)), 0, newEhi - 1);
                }

                us[i * 4 + j] = (short)( newUi);
                vs[i * 4 + j] = (short)(vShift + newVi);
            }
        }

        return 1;
    }

    internal int XyzToCube6x1(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float scalew = _finPad > 0 ? 1f - _finPad / (width / 6f) : 1f - _inPad;
        float scaleh = _finPad > 0 ? 1f - (float)(_finPad) / height : 1f - _inPad;
        float ew = width / 6f;
        int ehi = height;
        float uf = 0f, vf = 0f;
        int ui, vi;
        int ewi;
        int direction = 0, face;

        XyzToCube(vec, ref uf, ref vf, ref direction);

        uf *= scalew;
        vf *= scaleh;

        face = _inCubemapFaceOrder[direction];
        ewi = Ceil(ew * (face + 1)) - Ceil(ew * face);

        uf = 0.5f * ewi * (uf + 1f) - 0.5f;
        vf = 0.5f * ehi * (vf + 1f) - 0.5f;

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                int newUi = ui + j - 1;
                int newVi = vi + i - 1;
                int uShift;
                int newEwi;

                if (newUi >= 0 && newUi < ewi && newVi >= 0 && newVi < ehi)
                {
                    face = _inCubemapFaceOrder[direction];

                    uShift = Ceil(ew * face);
                }
                else
                {
                    uf = 2f * newUi / ewi - 1f;
                    vf = 2f * newVi / ehi - 1f;

                    uf /= scalew;
                    vf /= scaleh;

                    ProcessCubeCoordinates(uf, vf, direction, ref uf, ref vf, ref face);

                    uf *= scalew;
                    vf *= scaleh;

                    uShift = Ceil(ew * face);
                    newEwi = Ceil(ew * (face + 1)) - uShift;

                    newUi = Clip(Round(0.5f * newEwi * (uf + 1f)), 0, newEwi - 1);
                    newVi = Clip(Round(0.5f * ehi * (vf + 1f)), 0, ehi - 1);
                }

                us[i * 4 + j] = (short)(uShift + newUi);
                vs[i * 4 + j] = (short)( newVi);
            }
        }

        return 1;
    }

    internal void PrepareEquirectOut()
    {
        _flatRange[0] = (float)(_hFov * Math.PI / 360f);
        _flatRange[1] = (float)(_vFov * Math.PI / 360f);
    }

    internal int EquirectToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float phi = Rescale(i, width) * _flatRange[0];
        float theta = Rescale(j, height) * _flatRange[1];

        float sinPhi = MathF.Sin(phi);
        float cosPhi = MathF.Cos(phi);
        float sinTheta = MathF.Sin(theta);
        float cosTheta = MathF.Cos(theta);

        vec[0] = cosTheta * sinPhi;
        vec[1] = sinTheta;
        vec[2] = cosTheta * cosPhi;

        return 1;
    }

    internal int HequirectToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float phi = (float)(Rescale(i, width) * (Math.PI / 2));
        float theta = (float)(Rescale(j, height) * (Math.PI / 2));

        float sinPhi = MathF.Sin(phi);
        float cosPhi = MathF.Cos(phi);
        float sinTheta = MathF.Sin(theta);
        float cosTheta = MathF.Cos(theta);

        vec[0] = cosTheta * sinPhi;
        vec[1] = sinTheta;
        vec[2] = cosTheta * cosPhi;

        return 1;
    }

    internal void PrepareStereographicOut()
    {
        _flatRange[0] = (float)(MathF.Tan((float)(Math.Min(_hFov, 359f) * Math.PI / 720f)));
        _flatRange[1] = (float)(MathF.Tan((float)(Math.Min(_vFov, 359f) * Math.PI / 720f)));
    }

    internal int StereographicToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float x = Rescale(i, width) * _flatRange[0];
        float y = Rescale(j, height) * _flatRange[1];
        float r = Hypot(x, y);
        float theta = MathF.Atan(r) * 2f;
        float sinTheta = MathF.Sin(theta);

        if (r > 0f)
        {
            vec[0] = x / r * sinTheta;
            vec[1] = y / r * sinTheta;
            vec[2] = MathF.Cos(theta);
        }
        else
        {
            vec[0] = vec[1] = 0f;
            vec[2] = 1f;
        }

        return 1;
    }

    internal void PrepareStereographicIn()
    {
        _iflatRange[0] = (float)(MathF.Tan((float)(Math.Min(_ihFov, 359f) * Math.PI / 720f)));
        _iflatRange[1] = (float)(MathF.Tan((float)(Math.Min(_ivFov, 359f) * Math.PI / 720f)));
    }

    internal int XyzToStereographic(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float theta = MathF.Acos(vec[2]);
        float r = MathF.Tan(theta * 0.5f);
        float c = r / Hypot(vec[0], vec[1]);
        float x = vec[0] * c / _iflatRange[0];
        float y = vec[1] * c / _iflatRange[1];

        float uf = Scale(x, width);
        float vf = Scale(y, height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        bool visible = float.IsFinite(x) && float.IsFinite(y) && vi >= 0 && vi < height && ui >= 0 && ui < width;

        du = visible ? uf - ui : 0f;
        dv = visible ? vf - vi : 0f;

        if (visible)
            Window(us, vs, ui, vi, width, height);
        else
        {
            us.Clear();
            vs.Clear();
        }

        return visible ? 1 : 0;
    }

    internal void PrepareEquisolidOut()
    {
        _flatRange[0] = (float)(MathF.Sin((float)(_hFov * Math.PI / 720f)));
        _flatRange[1] = (float)(MathF.Sin((float)(_vFov * Math.PI / 720f)));
    }

    internal int EquisolidToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float x = Rescale(i, width) * _flatRange[0];
        float y = Rescale(j, height) * _flatRange[1];
        float r = Hypot(x, y);
        float theta = MathF.Asin(r) * 2f;
        float sinTheta = MathF.Sin(theta);

        if (r > 0f)
        {
            vec[0] = x / r * sinTheta;
            vec[1] = y / r * sinTheta;
            vec[2] = MathF.Cos(theta);
        }
        else
        {
            vec[0] = vec[1] = 0f;
            vec[2] = 1f;
        }

        return 1;
    }

    internal void PrepareEquisolidIn()
    {
        _iflatRange[0] = (float)(MathF.Sin((float)(Math.Min(_ihFov, 359f) * Math.PI / 720f)));
        _iflatRange[1] = (float)(MathF.Sin((float)(Math.Min(_ivFov, 359f) * Math.PI / 720f)));
    }

    internal int XyzToEquisolid(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float theta = MathF.Acos(vec[2]);
        float r = MathF.Sin(theta * 0.5f);
        float c = r / Hypot(vec[0], vec[1]);
        float x = vec[0] * c / _iflatRange[0];
        float y = vec[1] * c / _iflatRange[1];

        float uf = Scale(x, width);
        float vf = Scale(y, height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        bool visible = float.IsFinite(x) && float.IsFinite(y) && vi >= 0 && vi < height && ui >= 0 && ui < width;

        du = visible ? uf - ui : 0f;
        dv = visible ? vf - vi : 0f;

        if (visible)
            Window(us, vs, ui, vi, width, height);
        else
        {
            us.Clear();
            vs.Clear();
        }

        return visible ? 1 : 0;
    }

    internal void PrepareOrthographicOut()
    {
        _flatRange[0] = (float)(MathF.Sin((float)(Math.Min(_hFov, 180f) * Math.PI / 360f)));
        _flatRange[1] = (float)(MathF.Sin((float)(Math.Min(_vFov, 180f) * Math.PI / 360f)));
    }

    internal int OrthographicToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float x = Rescale(i, width) * _flatRange[0];
        float y = Rescale(j, height) * _flatRange[1];
        float r = Hypot(x, y);
        float theta = MathF.Asin(r);

        vec[2] = MathF.Cos(theta);
        if (vec[2] > 0)
        {
            vec[0] = x;
            vec[1] = y;

            return 1;
        }
        else
        {
            vec[0] = 0f;
            vec[1] = 0f;
            vec[2] = 1f;

            return 0;
        }
    }

    internal void PrepareOrthographicIn()
    {
        _iflatRange[0] = (float)(MathF.Sin((float)(Math.Min(_ihFov, 180f) * Math.PI / 360f)));
        _iflatRange[1] = (float)(MathF.Sin((float)(Math.Min(_ivFov, 180f) * Math.PI / 360f)));
    }

    internal int XyzToOrthographic(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float theta = MathF.Acos(vec[2]);
        float r = MathF.Sin(theta);
        float c = r / Hypot(vec[0], vec[1]);
        float x = vec[0] * c / _iflatRange[0];
        float y = vec[1] * c / _iflatRange[1];

        float uf = Scale(x, width);
        float vf = Scale(y, height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        bool visible = vec[2] >= 0f && float.IsFinite(x) && float.IsFinite(y) && vi >= 0 && vi < height && ui >= 0 && ui < width;

        du = visible ? uf - ui : 0f;
        dv = visible ? vf - vi : 0f;

        if (visible)
            Window(us, vs, ui, vi, width, height);
        else
        {
            us.Clear();
            vs.Clear();
        }

        return visible ? 1 : 0;
    }

    internal void PrepareEquirectIn()
    {
        _iflatRange[0] = (float)(_ihFov * Math.PI / 360f);
        _iflatRange[1] = (float)(_ivFov * Math.PI / 360f);
    }

    internal int XyzToEquirect(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float phi = MathF.Atan2(vec[0], vec[2]) / _iflatRange[0];
        float theta = MathF.Asin(vec[1]) / _iflatRange[1];

        float uf = Scale(phi, width);
        float vf = Scale(theta, height);

        int ui = Floor(uf);
        int vi = Floor(vf);
        bool visible;

        du = uf - ui;
        dv = vf - vi;

        visible = vi >= 0 && vi < height && ui >= 0 && ui < width;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                us[i * 4 + j] = (short)(Ereflectx(ui + j - 1, vi + i - 1, width, height));
                vs[i * 4 + j] = (short)(Reflecty(vi + i - 1, height));
            }
        }

        return visible ? 1 : 0;
    }

    internal int XyzToHequirect(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float phi = (float)(MathF.Atan2(vec[0], vec[2]) / (Math.PI / 2));
        float theta = (float)(MathF.Asin(vec[1]) / (Math.PI / 2));

        float uf = Scale(phi, width);
        float vf = Scale(theta, height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        bool visible = phi >= -(Math.PI / 2) && phi <= (Math.PI / 2);

        du = uf - ui;
        dv = vf - vi;

        Window(us, vs, ui, vi, width, height);

        return visible ? 1 : 0;
    }

    internal void PrepareFlatIn()
    {
        _iflatRange[0] = (float)(MathF.Tan((float)(0.5f * _ihFov * Math.PI / 180f)));
        _iflatRange[1] = (float)(MathF.Tan((float)(0.5f * _ivFov * Math.PI / 180f)));
    }

    internal int XyzToFlat(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float theta = MathF.Acos(vec[2]);
        float r = MathF.Tan(theta);
        float rr = MathF.Abs(r) < 1e+6f ? r : Hypot(width, height);
        float zf = vec[2];
        float h = Hypot(vec[0], vec[1]);
        float c = h <= 1e-6f ? 1f : rr / h;
        float uf = vec[0] * c / _iflatRange[0];
        float vf = vec[1] * c / _iflatRange[1];
        bool visible;
        int ui, vi;

        uf = zf >= 0f ? Scale(uf, width) : 0f;
        vf = zf >= 0f ? Scale(vf, height) : 0f;

        ui = Floor(uf);
        vi = Floor(vf);

        visible = vi >= 0 && vi < height && ui >= 0 && ui < width && zf >= 0f;

        du = uf - ui;
        dv = vf - vi;

        if (visible)
            Window(us, vs, ui, vi, width, height);
        else
        {
            us.Clear();
            vs.Clear();
        }

        return visible ? 1 : 0;
    }

    internal int XyzToMercator(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float phi = (float)(MathF.Atan2(vec[0], vec[2]) / Math.PI);
        float theta = (float)(ClipF((float)(MathF.Log((1f + vec[1]) / (1f - vec[1])) / (2f * Math.PI)), -1f, 1f));

        float uf = Scale(phi, width);
        float vf = Scale(theta, height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        Window(us, vs, ui, vi, width, height);

        return 1;
    }

    internal int MercatorToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float phi = (float)(Rescale(i, width) * Math.PI + (Math.PI / 2));
        float y = (float)(Rescale(j, height) * Math.PI);
        float div = MathF.Exp(2f * y) + 1f;

        float sinPhi = MathF.Sin(phi);
        float cosPhi = MathF.Cos(phi);
        float sinTheta = 2f * MathF.Exp(y) / div;
        float cosTheta = (MathF.Exp(2f * y) - 1f) / div;

        vec[0] = -sinTheta * cosPhi;
        vec[1] = cosTheta;
        vec[2] = sinTheta * sinPhi;

        return 1;
    }

    internal int XyzToBall(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float l = Hypot(vec[0], vec[1]);
        float r = (float)(MathF.Sqrt(1f - vec[2]) / Math.Sqrt(2));
        float d = l > 0f ? l : 1f;

        float uf = Scale(r * vec[0] / d, width);
        float vf = Scale(r * vec[1] / d, height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        Window(us, vs, ui, vi, width, height);

        return 1;
    }

    internal int BallToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float x = Rescale(i, width);
        float y = Rescale(j, height);
        float l = Hypot(x, y);

        if (l <= 1f)
        {
            float z = 2f * l * MathF.Sqrt(1f - l * l);

            vec[0] = z * x / (l > 0f ? l : 1f);
            vec[1] = z * y / (l > 0f ? l : 1f);
            vec[2] = 1f - 2f * l * l;
        }
        else
        {
            vec[0] = 0f;
            vec[1] = 1f;
            vec[2] = 0f;
            return 0;
        }

        return 1;
    }

    internal int HammerToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float x = Rescale(i, width);
        float y = Rescale(j, height);

        float xx = x * x;
        float yy = y * y;

        float z = MathF.Sqrt(1f - xx * 0.5f - yy * 0.5f);

        float a = (float)(Math.Sqrt(2) * x * z);
        float b = 2f * z * z - 1f;

        float aa = a * a;
        float bb = b * b;

        float w = MathF.Sqrt(1f - 2f * yy * z * z);

        vec[0] = w * 2f * a * b / (aa + bb);
        vec[1] = (float)(Math.Sqrt(2) * y * z);
        vec[2] = w * (bb - aa) / (aa + bb);

        return 1;
    }

    internal int XyzToHammer(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float theta = MathF.Atan2(vec[0], vec[2]);

        float z = MathF.Sqrt(1f + MathF.Sqrt(1f - vec[1] * vec[1]) * MathF.Cos(theta * 0.5f));
        float x = MathF.Sqrt(1f - vec[1] * vec[1]) * MathF.Sin(theta * 0.5f) / z;
        float y = vec[1] / z;

        float uf = (x + 1f) * width / 2f;
        float vf = (y + 1f) * height / 2f;

        int ui = Floor(uf);
        int vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        Window(us, vs, ui, vi, width, height);

        return 1;
    }

    internal int SinusoidalToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float theta = (float)(Rescale(j, height) * (Math.PI / 2));
        float phi = (float)(Rescale(i, width) * Math.PI / MathF.Cos(theta));

        float sinPhi = MathF.Sin(phi);
        float cosPhi = MathF.Cos(phi);
        float sinTheta = MathF.Sin(theta);
        float cosTheta = MathF.Cos(theta);

        vec[0] = cosTheta * sinPhi;
        vec[1] = sinTheta;
        vec[2] = cosTheta * cosPhi;

        return 1;
    }

    internal int XyzToSinusoidal(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float theta = MathF.Asin(vec[1]);
        float phi = MathF.Atan2(vec[0], vec[2]) * MathF.Cos(theta);

        float uf = (float)(Scale((float)(phi / Math.PI), width));
        float vf = (float)(Scale((float)(theta / (Math.PI / 2)), height));

        int ui = Floor(uf);
        int vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        Window(us, vs, ui, vi, width, height);

        return 1;
    }

    internal void PrepareEacIn()
    {
        _inCubemapFaceOrder[Right] = TopRight;
        _inCubemapFaceOrder[Left] = TopLeft;
        _inCubemapFaceOrder[Up] = BottomRight;
        _inCubemapFaceOrder[Down] = BottomLeft;
        _inCubemapFaceOrder[Front] = TopMiddle;
        _inCubemapFaceOrder[Back] = BottomMiddle;

        _inCubemapFaceRotation[TopLeft] = Rot0;
        _inCubemapFaceRotation[TopMiddle] = Rot0;
        _inCubemapFaceRotation[TopRight] = Rot0;
        _inCubemapFaceRotation[BottomLeft] = Rot270;
        _inCubemapFaceRotation[BottomMiddle] = Rot90;
        _inCubemapFaceRotation[BottomRight] = Rot270;
    }

    internal void PrepareEacOut()
    {
        _outCubemapDirectionOrder[TopLeft] = Left;
        _outCubemapDirectionOrder[TopMiddle] = Front;
        _outCubemapDirectionOrder[TopRight] = Right;
        _outCubemapDirectionOrder[BottomLeft] = Down;
        _outCubemapDirectionOrder[BottomMiddle] = Back;
        _outCubemapDirectionOrder[BottomRight] = Up;

        _outCubemapFaceRotation[TopLeft] = Rot0;
        _outCubemapFaceRotation[TopMiddle] = Rot0;
        _outCubemapFaceRotation[TopRight] = Rot0;
        _outCubemapFaceRotation[BottomLeft] = Rot270;
        _outCubemapFaceRotation[BottomMiddle] = Rot90;
        _outCubemapFaceRotation[BottomRight] = Rot270;
    }

    internal int EacToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float pixelPad = 2;
        float uPad = pixelPad / width;
        float vPad = pixelPad / height;

        int uFace, vFace, face;

        float lX, lY, lZ;

        float uf = (i + 0.5f) / width;
        float vf = (j + 0.5f) / height;

        // EAC has 2-pixel padding on faces except between faces on the same row
        // Padding pixels seems not to be stretched with tangent as regular pixels
        // Formulas below approximate original padding as close as I could get experimentally

        // Horizontal padding
        uf = 3f * (uf - uPad) / (1f - 2f * uPad);
        if (uf < 0f)
        {
            uFace = 0;
            uf -= 0.5f;
        }
        else if (uf >= 3f)
        {
            uFace = 2;
            uf -= 2.5f;
        }
        else
        {
            uFace = Floor(uf);
            uf = uf % 1f - 0.5f;
        }

        // Vertical padding
        vFace = Floor(vf * 2f);
        vf = (vf - vPad - 0.5f * vFace) / (0.5f - 2f * vPad) - 0.5f;

        if (uf >= -0.5f && uf < 0.5f)
        {
            uf = (float)(MathF.Tan((float)((Math.PI / 2) * uf)));
        }
        else
        {
            uf = 2f * uf;
        }
        if (vf >= -0.5f && vf < 0.5f)
        {
            vf = (float)(MathF.Tan((float)((Math.PI / 2) * vf)));
        }
        else
        {
            vf = 2f * vf;
        }

        face = uFace + 3 * vFace;

        switch (face)
        {
        case TopLeft:
            lX = -1f;
            lY = vf;
            lZ = uf;
            break;
        case TopMiddle:
            lX = uf;
            lY = vf;
            lZ = 1f;
            break;
        case TopRight:
            lX = 1f;
            lY = vf;
            lZ = -uf;
            break;
        case BottomLeft:
            lX = -vf;
            lY = 1f;
            lZ = -uf;
            break;
        case BottomMiddle:
            lX = -vf;
            lY = -uf;
            lZ = -1f;
            break;
        case BottomRight:
            lX = -vf;
            lY = -1f;
            lZ = uf;
            break;
        default:
            throw new InvalidOperationException();
        }

        vec[0] = lX;
        vec[1] = lY;
        vec[2] = lZ;

        return 1;
    }

    internal int XyzToEac(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float pixelPad = 2;
        float uPad = pixelPad / width;
        float vPad = pixelPad / height;

        float uf = 0f, vf = 0f;
        int ui, vi;
        int direction = 0, face;
        int uFace, vFace;

        XyzToCube(vec, ref uf, ref vf, ref direction);

        face = _inCubemapFaceOrder[direction];
        uFace = face % 3;
        vFace = face / 3;

        uf = (float)((2 / Math.PI) * MathF.Atan(uf) + 0.5f);
        vf = (float)((2 / Math.PI) * MathF.Atan(vf) + 0.5f);

        // These formulas are inversed from eacToXyz ones
        uf = (uf + uFace) * (1f - 2f * uPad) / 3f + uPad;
        vf = vf * (0.5f - 2f * vPad) + vPad + 0.5f * vFace;

        uf *= width;
        vf *= height;

        uf -= 0.5f;
        vf -= 0.5f;

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        Window(us, vs, ui, vi, width, height);

        return 1;
    }

    internal void PrepareFlatOut()
    {
        _flatRange[0] = (float)(MathF.Tan((float)(0.5f * _hFov * Math.PI / 180f)));
        _flatRange[1] = (float)(MathF.Tan((float)(0.5f * _vFov * Math.PI / 180f)));
    }

    internal int FlatToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float lX = _flatRange[0] * Rescale(i, width);
        float lY = _flatRange[1] * Rescale(j, height);

        vec[0] = lX;
        vec[1] = lY;
        vec[2] = 1f;

        return 1;
    }

    internal void PrepareFisheyeOut()
    {
        _flatRange[0] = _hFov / 180f;
        _flatRange[1] = _vFov / 180f;
    }

    internal int FisheyeToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float uf = _flatRange[0] * Rescale(i, width);
        float vf = _flatRange[1] * Rescale(j, height);

        float phi = MathF.Atan2(vf, uf);
        float theta = (float)((Math.PI / 2) * (1f - Hypot(uf, vf)));

        float sinPhi = MathF.Sin(phi);
        float cosPhi = MathF.Cos(phi);
        float sinTheta = MathF.Sin(theta);
        float cosTheta = MathF.Cos(theta);

        vec[0] = cosTheta * cosPhi;
        vec[1] = cosTheta * sinPhi;
        vec[2] = sinTheta;

        return 1;
    }

    internal void PrepareFisheyeIn()
    {
        _iflatRange[0] = _ihFov / 180f;
        _iflatRange[1] = _ivFov / 180f;
    }

    internal int XyzToFisheye(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float h = Hypot(vec[0], vec[1]);
        float lh = h > 0f ? h : 1f;
        float phi = (float)(MathF.Atan2(h, vec[2]) / Math.PI);

        float uf = vec[0] / lh * phi / _iflatRange[0];
        float vf = vec[1] / lh * phi / _iflatRange[1];

        bool visible = -0.5f < uf && uf < 0.5f && -0.5f < vf && vf < 0.5f;
        int ui, vi;

        uf = Scale(uf * 2f, width);
        vf = Scale(vf * 2f, height);

        ui = Floor(uf);
        vi = Floor(vf);

        du = visible ? uf - ui : 0f;
        dv = visible ? vf - vi : 0f;

        if (visible)
            Window(us, vs, ui, vi, width, height);
        else
        {
            us.Clear();
            vs.Clear();
        }

        return visible ? 1 : 0;
    }

    internal int PanniniToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float uf = Rescale(i, width);
        float vf = Rescale(j, height);

        float d = _hFov;
        float k = uf * uf / ((d + 1f) * (d + 1f));
        float dscr = k * k * d * d - (k + 1f) * (k * d * d - 1f);
        float clon = (-k * d + MathF.Sqrt(dscr)) / (k + 1f);
        float S = (d + 1f) / (d + clon);
        float lon = MathF.Atan2(uf, S * clon);
        float lat = MathF.Atan2(vf, S);

        vec[0] = MathF.Sin(lon) * MathF.Cos(lat);
        vec[1] = MathF.Sin(lat);
        vec[2] = MathF.Cos(lon) * MathF.Cos(lat);

        return 1;
    }

    internal int XyzToPannini(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float phi = MathF.Atan2(vec[0], vec[2]);
        float theta = MathF.Asin(vec[1]);

        float d = _ihFov;
        float S = (d + 1f) / (d + MathF.Cos(phi));

        float x = S * MathF.Sin(phi);
        float y = S * MathF.Tan(theta);

        float uf = Scale(x, width);
        float vf = Scale(y, height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        bool visible = vi >= 0 && vi < height && ui >= 0 && ui < width && vec[2] >= 0f;

        du = uf - ui;
        dv = vf - vi;

        if (visible)
            Window(us, vs, ui, vi, width, height);
        else
        {
            us.Clear();
            vs.Clear();
        }

        return visible ? 1 : 0;
    }

    internal void PrepareCylindricalOut()
    {
        _flatRange[0] = (float)(Math.PI * _hFov / 360f);
        _flatRange[1] = (float)(MathF.Tan((float)(0.5f * _vFov * Math.PI / 180f)));
    }

    internal int CylindricalToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float uf = _flatRange[0] * Rescale(i, width);
        float vf = _flatRange[1] * Rescale(j, height);

        float phi = uf;
        float theta = MathF.Atan(vf);

        float sinPhi = MathF.Sin(phi);
        float cosPhi = MathF.Cos(phi);
        float sinTheta = MathF.Sin(theta);
        float cosTheta = MathF.Cos(theta);

        vec[0] = cosTheta * sinPhi;
        vec[1] = sinTheta;
        vec[2] = cosTheta * cosPhi;

        return 1;
    }

    internal void PrepareCylindricalIn()
    {
        _iflatRange[0] = (float)(Math.PI * _ihFov / 360f);
        _iflatRange[1] = (float)(MathF.Tan((float)(0.5f * _ivFov * Math.PI / 180f)));
    }

    internal int XyzToCylindrical(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float phi = MathF.Atan2(vec[0], vec[2]) / _iflatRange[0];
        float theta = MathF.Asin(vec[1]);

        float uf = Scale(phi, width);
        float vf = Scale(MathF.Tan(theta) / _iflatRange[1], height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        bool visible = vi >= 0 && vi < height && ui >= 0 && ui < width && theta <= Math.PI * _ivFov / 180f && theta >= -Math.PI * _ivFov / 180f;

        du = uf - ui;
        dv = vf - vi;

        if (visible)
            Window(us, vs, ui, vi, width, height);
        else
        {
            us.Clear();
            vs.Clear();
        }

        return visible ? 1 : 0;
    }

    internal void PrepareCylindricaleaOut()
    {
        _flatRange[0] = (float)(_hFov * Math.PI / 360f);
        _flatRange[1] = _vFov / 180f;
    }

    internal void PrepareCylindricaleaIn()
    {
        _iflatRange[0] = (float)(Math.PI * _ihFov / 360f);
        _iflatRange[1] = _ivFov / 180f;
    }

    internal int CylindricaleaToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float uf = _flatRange[0] * Rescale(i, width);
        float vf = _flatRange[1] * Rescale(j, height);

        float phi = uf;
        float theta = MathF.Asin(vf);

        float sinPhi = MathF.Sin(phi);
        float cosPhi = MathF.Cos(phi);
        float sinTheta = MathF.Sin(theta);
        float cosTheta = MathF.Cos(theta);

        vec[0] = cosTheta * sinPhi;
        vec[1] = sinTheta;
        vec[2] = cosTheta * cosPhi;

        return 1;
    }

    internal int XyzToCylindricalea(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float phi = MathF.Atan2(vec[0], vec[2]) / _iflatRange[0];
        float theta = MathF.Asin(vec[1]);

        float uf = Scale(phi, width);
        float vf = Scale(MathF.Sin(theta) / _iflatRange[1], height);

        int ui = Floor(uf);
        int vi = Floor(vf);

        bool visible = vi >= 0 && vi < height && ui >= 0 && ui < width && theta <= Math.PI * _ivFov / 180f && theta >= -Math.PI * _ivFov / 180f;

        du = uf - ui;
        dv = vf - vi;

        if (visible)
            Window(us, vs, ui, vi, width, height);
        else
        {
            us.Clear();
            vs.Clear();
        }

        return visible ? 1 : 0;
    }

    internal int PerspectiveToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float uf = Rescale(i, width);
        float vf = Rescale(j, height);
        float rh = Hypot(uf, vf);
        float sinzz = 1f - rh * rh;
        float h = 1f + _vFov;
        float sinz = (h - MathF.Sqrt(sinzz)) / (h / rh + rh / h);
        float sinz2 = sinz * sinz;

        if (sinz2 <= 1f)
        {
            float cosz = MathF.Sqrt(1f - sinz2);

            float theta = MathF.Asin(cosz);
            float phi = MathF.Atan2(uf, vf);

            float sinPhi = MathF.Sin(phi);
            float cosPhi = MathF.Cos(phi);
            float sinTheta = MathF.Sin(theta);
            float cosTheta = MathF.Cos(theta);

            vec[0] = cosTheta * sinPhi;
            vec[1] = cosTheta * cosPhi;
            vec[2] = sinTheta;
        }
        else
        {
            vec[0] = 0f;
            vec[1] = 1f;
            vec[2] = 0f;
            return 0;
        }

        return 1;
    }

    internal int TetrahedronToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float uf = ((float)i + 0.5f) / width;
        float vf = ((float)j + 0.5f) / height;

        vec[0] = uf < 0.5f ? uf * 4f - 1f : 3f - uf * 4f;
        vec[1] = 1f - vf * 2f;
        vec[2] = 2f * MathF.Abs(1f - MathF.Abs(1f - uf * 2f + vf)) - 1f;

        return 1;
    }

    internal int XyzToTetrahedron(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float d0 = vec[0] * 1f + vec[1] * 1f + vec[2] *-1f;
        float d1 = vec[0] *-1f + vec[1] *-1f + vec[2] *-1f;
        float d2 = vec[0] * 1f + vec[1] *-1f + vec[2] * 1f;
        float d3 = vec[0] *-1f + vec[1] * 1f + vec[2] * 1f;
        float d = Math.Max(d0, Math.Max(Math.Max(d1, d2), d3));

        float uf, vf, x, y, z;
        int ui, vi;

        x = vec[0] / d;
        y = vec[1] / d;
        z = -vec[2] / d;

        vf = 0.5f - y * 0.5f;

        if ((x + y >= 0f && y + z >= 0f && -z - x <= 0f) ||
            (x + y <= 0f && -y + z >= 0f && z - x >= 0f))
            {
            uf = 0.25f * x + 0.25f;
        }
        else
        {
            uf = 0.75f - 0.25f * x;
        }

        uf *= width;
        vf *= height;

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                us[i * 4 + j] = (short)(Reflectx(ui + j - 1, vi + i - 1, width, height));
                vs[i * 4 + j] = (short)(Reflecty(vi + i - 1, height));
            }
        }

        return 1;
    }

    internal void PrepareDfisheyeIn()
    {
        _iflatRange[0] = _ihFov / 360f;
        _iflatRange[1] = _ivFov / 360f;
    }

    internal int DfisheyeToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float ew = width * 0.5f;
        float eh = height;

        int ei = (int)(i >= ew ? i - ew : i);
        float m = i >= ew ? 1f : -1f;

        float uf = _flatRange[0] * Rescale(ei, ew);
        float vf = _flatRange[1] * Rescale(j, eh);

        float h = Hypot(uf, vf);
        float lh = h > 0f ? h : 1f;
        float theta = (float)(m * (Math.PI / 2) * (1f - h));

        float sinTheta = MathF.Sin(theta);
        float cosTheta = MathF.Cos(theta);

        vec[0] = cosTheta * m * uf / lh;
        vec[1] = cosTheta * vf / lh;
        vec[2] = sinTheta;

        return 1;
    }

    internal int XyzToDfisheye(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float ew = width * 0.5f;
        float eh = height;

        float h = Hypot(vec[0], vec[1]);
        float lh = h > 0f ? h : 1f;
        float theta = (float)(MathF.Acos(MathF.Abs(vec[2])) / Math.PI);

        float uf = Scale(theta * (vec[0] / lh) / _iflatRange[0], ew);
        float vf = Scale(theta * (vec[1] / lh) / _iflatRange[1], eh);

        int ui, vi;
        int uShift;

        if (vec[2] >= 0f)
        {
            uShift = Ceil(ew);
        }
        else
        {
            uShift = 0;
            uf = ew - uf - 1f;
        }

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                us[i * 4 + j] = (short)(uShift + Clip(ui + j - 1, 0, (int)(ew - 1)));
                vs[i * 4 + j] = (short)(Clip( vi + i - 1, 0, height - 1));
            }
        }

        return 1;
    }

    internal int BarrelToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float scale = 0.99f;
        float lX, lY, lZ;

        if (i < 4 * width / 5)
        {
            float thetaRange = (float)((Math.PI / 4));

            int ew = 4 * width / 5;
            int eh = height;

            float phi = (float)(Rescale(i, ew) * Math.PI / scale);
            float theta = Rescale(j, eh) * thetaRange / scale;

            float sinPhi = MathF.Sin(phi);
            float cosPhi = MathF.Cos(phi);
            float sinTheta = MathF.Sin(theta);
            float cosTheta = MathF.Cos(theta);

            lX = cosTheta * sinPhi;
            lY = sinTheta;
            lZ = cosTheta * cosPhi;
        }
        else
        {
            int ew = width / 5;
            int eh = height / 2;

            float uf = 0f, vf = 0f;

            // Up
            if (j < eh)
            {
                uf = Rescale(i - 4 * ew, ew);
                vf = Rescale(j, eh);

                uf /= scale;
                vf /= scale;

                lX = uf;
                lY = -1f;
                lZ = vf;
            // Down
            }
            else
            {
                uf = Rescale(i - 4 * ew, ew);
                vf = Rescale(j - eh, eh);

                uf /= scale;
                vf /= scale;

                lX = uf;
                lY = 1f;
                lZ = -vf;
            }
        }

        vec[0] = lX;
        vec[1] = lY;
        vec[2] = lZ;

        return 1;
    }

    internal int XyzToBarrel(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float scale = 0.99f;

        float phi = MathF.Atan2(vec[0], vec[2]);
        float theta = MathF.Asin(vec[1]);
        float thetaRange = (float)((Math.PI / 4));

        int ew, eh;
        int uShift, vShift;
        float uf = 0f, vf = 0f;
        int ui, vi;

        if (theta > -thetaRange && theta < thetaRange)
        {
            ew = 4 * width / 5;
            eh = height;

            uShift = 0;
            vShift = 0;

            uf = (float)((phi / Math.PI * scale + 1f) * ew / 2f);
            vf = (theta / thetaRange * scale + 1f) * eh / 2f;
        }
        else
        {
            ew = width / 5;
            eh = height / 2;

            uShift = 4 * ew;

            // Up
            if (theta < 0f)
            {
                uf = -vec[0] / vec[1];
                vf = -vec[2] / vec[1];
                vShift = 0;
            // Down
            }
            else
            {
                uf = vec[0] / vec[1];
                vf = -vec[2] / vec[1];
                vShift = eh;
            }

            uf = 0.5f * ew * (uf * scale + 1f);
            vf = 0.5f * eh * (vf * scale + 1f);
        }

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                us[i * 4 + j] = (short)(uShift + Clip(ui + j - 1, 0, (int)(ew - 1)));
                vs[i * 4 + j] = (short)(vShift + Clip(vi + i - 1, 0, eh - 1));
            }
        }

        return 1;
    }

    internal int XyzToBarrelsplit(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float phi = MathF.Atan2(vec[0], vec[2]);
        float theta = MathF.Asin(vec[1]);

        float thetaRange = (float)((Math.PI / 4));

        int ew, eh;
        int uShift, vShift;
        float uf = 0f, vf = 0f;
        int ui, vi;

        if (theta >= -thetaRange && theta <= thetaRange)
        {
            float scalew = _finPad > 0 ? 1f - _finPad / (width * 2f / 3f) : 1f - _inPad;
            float scaleh = _finPad > 0 ? 1f - _finPad / (height / 2f) : 1f - _inPad;

            ew = width / 3 * 2;
            eh = height / 2;

            uShift = 0;
            vShift = (phi >= (Math.PI / 2) || phi < -(Math.PI / 2) ? eh : 0);

            uf = (float)(phi % (float)(Math.PI / 2) / (Math.PI / 2));
            vf = (float)(theta / (Math.PI / 4));

            if (vShift != 0)
                uf = uf >= 0f ? (uf - 1f) % 1f : (uf + 1f) % 1f;

            uf = (uf * scalew + 1f) * width / 3f;
            vf = (vf * scaleh + 1f) * height / 4f;
        }
        else
        {
            float scalew = _finPad > 0 ? 1f - _finPad / (width / 3f) : 1f - _inPad;
            float scaleh = _finPad > 0 ? 1f - _finPad / (height / 4f) : 1f - _inPad;

            ew = width / 3;
            eh = height / 4;

            uShift = 2 * ew;

            uf = vec[0] / vec[1] * scalew;
            vf = vec[2] / vec[1] * scaleh;

            if (theta <= 0f && theta >= -(Math.PI / 2) &&
                phi <= (Math.PI / 2) && phi >= -(Math.PI / 2))
                {
                // front top
                uf *= -1.0f;
                vf = -(vf + 1f) * scaleh + 1f;
                vShift = 0;
            }
            else if (theta >= 0f && theta <= (Math.PI / 2) &&
                       phi <= (Math.PI / 2) && phi >= -(Math.PI / 2))
                       {
                // front bottom
                vf = -(vf - 1f) * scaleh;
                vShift = (int)(height * 0.25f);
            }
            else if (theta <= 0f && theta >= -(Math.PI / 2))
            {
                // back top
                vf = (vf - 1f) * scaleh + 1f;
                vShift = (int)(height * 0.5f);
            }
            else
            {
                // back bottom
                uf *= -1.0f;
                vf = (vf + 1f) * scaleh;
                vShift = (int)(height * 0.75f);
            }

            uf = 0.5f * width / 3f * (uf + 1f);
            vf *= height * 0.25f;
        }

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                us[i * 4 + j] = (short)(uShift + Clip(ui + j - 1, 0, (int)(ew - 1)));
                vs[i * 4 + j] = (short)(vShift + Clip(vi + i - 1, 0, eh - 1));
            }
        }

        return 1;
    }

    internal int BarrelsplitToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float x = (i + 0.5f) / width;
        float y = (j + 0.5f) / height;
        float lX, lY, lZ;
        int ret;

        if (x < 2f / 3f)
        {
            float scalew = _foutPad > 0 ? 1f - _foutPad / (width * 2f / 3f) : 1f - _outPad;
            float scaleh = _foutPad > 0 ? 1f - _foutPad / (height / 2f) : 1f - _outPad;

            float back = MathF.Floor(y * 2f);

            float phi = (float)(((3f / 2f * x - 0.5f) / scalew - back) * Math.PI);
            float theta = (float)((y - 0.25f - 0.5f * back) / scaleh * Math.PI);

            float sinPhi = MathF.Sin(phi);
            float cosPhi = MathF.Cos(phi);
            float sinTheta = MathF.Sin(theta);
            float cosTheta = MathF.Cos(theta);

            lX = cosTheta * sinPhi;
            lY = sinTheta;
            lZ = cosTheta * cosPhi;

            ret = 1;
        }
        else
        {
            float scalew = _foutPad > 0 ? 1f - _foutPad / (width / 3f) : 1f - _outPad;
            float scaleh = _foutPad > 0 ? 1f - _foutPad / (height / 4f) : 1f - _outPad;

            float facef = MathF.Floor(y * 4f);
            int face = (int)facef;
            float dirVert = (face == 1 || face == 3) ? 1.0f : -1.0f;
            float uf = 0f, vf = 0f;

            uf = x * 3f - 2f;

            switch (face)
            {
            // front top
            case 0:
            // front bottom
            case 1:
                uf = 1f - uf;
                vf = (0.5f - 2f * y) / scaleh + facef;
                break;
            // back top
            case 2:
            // back bottom
            case 3:
                vf = (y * 2f - 1.5f) / scaleh + 3f - facef;
                break;
            default:
            throw new InvalidOperationException();
            }
            lX = (0.5f - uf) / scalew;
            lY = 0.5f * dirVert;
            lZ = (vf - 0.5f) * dirVert / scaleh;
            ret = (lX * lX * scalew * scalew + lZ * lZ * scaleh * scaleh) < 0.5f * 0.5f ? 1 : 0;
        }

        vec[0] = lX;
        vec[1] = lY;
        vec[2] = lZ;

        return ret;
    }

    internal int TspyramidToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float x = (i + 0.5f) / width;
        float y = (j + 0.5f) / height;

        if (x < 0.5f)
        {
            vec[0] = x * 4f - 1f;
            vec[1] = (y * 2f - 1f);
            vec[2] = 1f;
        }
        else if (x >= 0.6875f && x < 0.8125f &&
                   y >= 0.375f && y < 0.625f)
                   {
            vec[0] = -(x - 0.6875f) * 16f + 1f;
            vec[1] = (y - 0.375f) * 8f - 1f;
            vec[2] = -1f;
        }
        else if (0.5f <= x && x < 0.6875f &&
                   ((0f <= y && y < 0.375f && y >= 2f * (x - 0.5f)) ||
                    (0.375f <= y && y < 0.625f) ||
                    (0.625f <= y && y < 1f && y <= 2f * (1f - x))))
                    {
            vec[0] = 1f;
            vec[1] = 2f * (y - 2f * x + 1f) / (3f - 4f * x) - 1f;
            vec[2] = -2f * (x - 0.5f) / 0.1875f + 1f;
        }
        else if (0.8125f <= x && x < 1f &&
                   ((0f <= y && y < 0.375f && x >= (1f - y / 2f)) ||
                    (0.375f <= y && y < 0.625f) ||
                    (0.625f <= y && y < 1f && y <= (2f * x - 1f))))
                    {
            vec[0] = -1f;
            vec[1] = 2f * (y + 2f * x - 2f) / (4f * x - 3f) - 1f;
            vec[2] = 2f * (x - 0.8125f) / 0.1875f - 1f;
        }
        else if (0f <= y && y < 0.375f &&
                   ((0.5f <= x && x < 0.8125f && y < 2f * (x - 0.5f)) ||
                    (0.6875f <= x && x < 0.8125f) ||
                    (0.8125f <= x && x < 1f && x < (1f - y / 2f))))
                    {
            vec[0] = 2f * (1f - x - 0.5f * y) / (0.5f - y) - 1f;
            vec[1] = -1f;
            vec[2] = 2f * (0.375f - y) / 0.375f - 1f;
        }
        else
        {
            vec[0] = 2f * (0.5f - x + 0.5f * y) / (y - 0.5f) - 1f;
            vec[1] = 1f;
            vec[2] = -2f * (1f - y) / 0.375f + 1f;
        }

        return 1;
    }

    internal int XyzToTspyramid(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float uf = 0f, vf = 0f;
        int ui, vi;
        int face = 0;

        XyzToCube(vec, ref uf, ref vf, ref face);

        uf = (uf + 1f) * 0.5f;
        vf = (vf + 1f) * 0.5f;

        switch (face)
        {
        case Up:
            uf = 0.1875f * vf - 0.375f * uf * vf - 0.125f * uf + 0.8125f;
            vf = 0.375f - 0.375f * vf;
            break;
        case Front:
            uf = 0.5f * uf;
            break;
        case Down:
            uf = 1f - 0.1875f * vf - 0.5f * uf + 0.375f * uf * vf;
            vf = 1f - 0.375f * vf;
            break;
        case Left:
            vf = 0.25f * vf + 0.75f * uf * vf - 0.375f * uf + 0.375f;
            uf = 0.1875f * uf + 0.8125f;
            break;
        case Right:
            vf = 0.375f * uf - 0.75f * uf * vf + vf;
            uf = 0.1875f * uf + 0.5f;
            break;
        case Back:
            uf = 0.125f * uf + 0.6875f;
            vf = 0.25f * vf + 0.375f;
            break;
        }

        uf *= width;
        vf *= height;

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                us[i * 4 + j] = (short)(Reflectx(ui + j - 1, vi + i - 1, width, height));
                vs[i * 4 + j] = (short)(Reflecty(vi + i - 1, height));
            }
        }

        return 1;
    }

    internal int OctahedronToXyz(int i, int j, int width, int height, Span<float> vec)
    {
        float x = Rescale(i, width);
        float y = Rescale(j, height);
        float ax = MathF.Abs(x);
        float ay = MathF.Abs(y);

        vec[2] = 1f - (ax + ay);
        if (ax + ay > 1f)
        {
            vec[0] = (1f - ay) * Sign(x);
            vec[1] = (1f - ax) * Sign(y);
        }
        else
        {
            vec[0] = x;
            vec[1] = y;
        }

        return 1;
    }

    internal int XyzToOctahedron(ReadOnlySpan<float> vec, int width, int height, Span<short> us, Span<short> vs, ref float du, ref float dv)
    {
        float uf, vf, zf;
        int ui, vi;
        float div = MathF.Abs(vec[0]) + MathF.Abs(vec[1]) + MathF.Abs(vec[2]);

        uf = vec[0] / div;
        vf = vec[1] / div;
        zf = vec[2];

        if (zf < 0f)
        {
            zf = vf;
            vf = (1f - MathF.Abs(uf)) * Sign(zf);
            uf = (1f - MathF.Abs(zf)) * Sign(uf);
        }

        uf = Scale(uf, width);
        vf = Scale(vf, height);

        ui = Floor(uf);
        vi = Floor(vf);

        du = uf - ui;
        dv = vf - vi;

        Window(us, vs, ui, vi, width, height);

        return 1;
    }
}
