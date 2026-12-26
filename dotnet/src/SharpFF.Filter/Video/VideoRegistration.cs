namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterVideo()
    {
        RegisterGeometry();
        RegisterDrawing();
        RegisterDeinterlace();
        RegisterBlur();
        RegisterAdjust();
        RegisterRotate();
        RegisterCurves();
        RegisterVignette();
        RegisterConcat();
        RegisterLut3d();
    }
}
