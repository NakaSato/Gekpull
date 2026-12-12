#:project ../Gekpull.csproj
// Regenerates Assets/icon/*: cd tools && dotnet run make-icon.cs -- ../Assets/icon && iconutil -c icns ../Assets/icon/AppIcon.iconset -o ../Assets/icon/gekpull.icns
using SkiaSharp;

var outDir = args[0];
Directory.CreateDirectory(outDir);

SKBitmap Render(int size, bool macPadding)
{
    var bmp = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
    using var c = new SKCanvas(bmp);
    c.Clear(SKColors.Transparent);
    float s = size / 1024f;
    c.Scale(s);

    // macOS: 824px body centered on a 1024 canvas; Windows/small sizes: nearly full-bleed
    float inset = macPadding ? 100 : 24;
    var body = new SKRect(inset, inset, 1024 - inset, 1024 - inset);
    float radius = body.Width * 0.225f;

    if (macPadding)
    {
        using var shadow = new SKPaint { Color = new SKColor(0, 0, 0, 90), IsAntialias = true,
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 18) };
        c.DrawRoundRect(new SKRect(body.Left, body.Top + 14, body.Right, body.Bottom + 14), radius, radius, shadow);
    }

    // background gradient
    using (var bg = new SKPaint { IsAntialias = true })
    {
        bg.Shader = SKShader.CreateLinearGradient(new SKPoint(body.Left, body.Top), new SKPoint(body.Right, body.Bottom),
            [new SKColor(0x1E, 0x29, 0x3B), new SKColor(0x0B, 0x12, 0x20)], SKShaderTileMode.Clamp);
        c.DrawRoundRect(body, radius, radius, bg);
    }

    c.Save();
    using (var clip = new SKPath()) { clip.AddRoundRect(body, radius, radius); c.ClipPath(clip, antialias: true); }

    // faint grid (skipped at tiny sizes where it turns into noise)
    if (size >= 64)
    {
        using var grid = new SKPaint { Color = new SKColor(255, 255, 255, 18), StrokeWidth = 3, IsAntialias = true };
        for (float x = body.Left + 103; x < body.Right; x += 103) c.DrawLine(x, body.Top, x, body.Bottom, grid);
        for (float y = body.Top + 103; y < body.Bottom; y += 103) c.DrawLine(body.Left, y, body.Right, y, grid);
    }

    // signal: square wave (serial frame) -> smooth data curve
    float mid = 512, hi = 400, lo = 624;
    float x0 = body.Left + 40;
    var path = new SKPath();
    path.MoveTo(x0, mid);
    path.LineTo(250, mid); path.LineTo(250, hi); path.LineTo(330, hi); path.LineTo(330, lo);
    path.LineTo(410, lo); path.LineTo(410, hi); path.LineTo(470, hi); path.LineTo(470, mid);
    path.CubicTo(560, mid, 580, 330, 660, 330);
    path.CubicTo(740, 330, 750, 560, 830, 470);
    path.LineTo(body.Right + 10, 400);

    float stroke = size <= 32 ? 64 : size <= 64 ? 52 : 40;
    using (var glow = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = stroke * 2.2f,
        StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(0x22, 0xD3, 0xEE, 55),
        MaskFilter = size >= 64 ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 22) : null })
        c.DrawPath(path, glow);

    using (var line = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = stroke,
        StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round })
    {
        line.Shader = SKShader.CreateLinearGradient(new SKPoint(body.Left, 0), new SKPoint(body.Right, 0),
            [new SKColor(0x38, 0xBD, 0xF8), new SKColor(0x22, 0xD3, 0xEE), new SKColor(0x4A, 0xDE, 0x80)],
            [0f, 0.45f, 1f], SKShaderTileMode.Clamp);
        c.DrawPath(path, line);
    }

    // sample points on the curve (poll ticks)
    if (size >= 48)
    {
        using var dot = new SKPaint { IsAntialias = true, Color = SKColors.White };
        using var ring = new SKPaint { IsAntialias = true, Color = new SKColor(0x4A, 0xDE, 0x80) };
        foreach (var (x, y) in new[] { (660f, 330f), (830f, 470f) })
        {
            c.DrawCircle(x, y, 38, ring);
            c.DrawCircle(x, y, 18, dot);
        }
    }
    c.Restore();

    // subtle top highlight
    using (var hl = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 4,
        Color = new SKColor(255, 255, 255, 40) })
        c.DrawRoundRect(new SKRect(body.Left + 2, body.Top + 2, body.Right - 2, body.Bottom - 2), radius, radius, hl);

    return bmp;
}

void SavePng(SKBitmap b, string path)
{
    using var data = b.Encode(SKEncodedImageFormat.Png, 100);
    File.WriteAllBytes(path, data.ToArray());
}

// macOS iconset
var iconset = Path.Combine(outDir, "AppIcon.iconset");
Directory.CreateDirectory(iconset);
foreach (var pt in new[] { 16, 32, 128, 256, 512 })
{
    SavePng(Render(pt, true), Path.Combine(iconset, $"icon_{pt}x{pt}.png"));
    SavePng(Render(pt * 2, true), Path.Combine(iconset, $"icon_{pt}x{pt}@2x.png"));
}

// Windows .ico (PNG-compressed entries), full-bleed
int[] icoSizes = [16, 24, 32, 48, 64, 128, 256];
var pngs = icoSizes.Select(sz => { using var b = Render(sz, false); using var d = b.Encode(SKEncodedImageFormat.Png, 100); return d.ToArray(); }).ToList();
using (var fs = File.Create(Path.Combine(outDir, "gekpull.ico")))
using (var w = new BinaryWriter(fs))
{
    w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)icoSizes.Length);
    int offset = 6 + 16 * icoSizes.Length;
    for (int i = 0; i < icoSizes.Length; i++)
    {
        int sz = icoSizes[i];
        w.Write((byte)(sz >= 256 ? 0 : sz)); w.Write((byte)(sz >= 256 ? 0 : sz));
        w.Write((byte)0); w.Write((byte)0); w.Write((ushort)1); w.Write((ushort)32);
        w.Write(pngs[i].Length); w.Write(offset);
        offset += pngs[i].Length;
    }
    foreach (var p in pngs) w.Write(p);
}

SavePng(Render(1024, true), Path.Combine(outDir, "gekpull-1024.png"));
SavePng(Render(256, false), Path.Combine(outDir, "gekpull-256.png"));
Console.WriteLine("done");
