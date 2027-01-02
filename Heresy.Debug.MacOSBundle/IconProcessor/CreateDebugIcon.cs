#:package SkiaSharp@3.119.0

using System;
using System.Diagnostics;
using System.IO;
using SkiaSharp;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: dotnet run CreateDebugIcon.cs <input.png> <output.icns>");
    return 1;
}

string inputPngPath = Path.GetFullPath(args[0]);
string outputIcnsPath = Path.GetFullPath(args[1]);

if (!File.Exists(inputPngPath))
{
    Console.Error.WriteLine($"Error: Input file not found: {inputPngPath}");
    return 1;
}

if (Path.GetDirectoryName(outputIcnsPath) is string outputIcnsContainerPath)
    Directory.CreateDirectory(outputIcnsContainerPath);

string? iconutilPath = FindExecutableInPath("iconutil");
if (iconutilPath is null)
{
    Console.Error.WriteLine("Error: Could not locate 'iconutil' in PATH.");
    return 1;
}

using var sourceBitmap = SKBitmap.Decode(inputPngPath);
if (sourceBitmap is null)
{
    Console.Error.WriteLine($"Error: Failed to decode PNG: {inputPngPath}");
    return 1;
}

// Standard macOS .iconset entries: (target pixel dimension, exact filename required by iconutil)
var iconSizes = new (int Size, string FileName)[]
{
    (16,   "icon_16x16.png"),
    (32,   "icon_16x16@2x.png"),
    (32,   "icon_32x32.png"),
    (64,   "icon_32x32@2x.png"),
    (128,  "icon_128x128.png"),
    (256,  "icon_128x128@2x.png"),
    (256,  "icon_256x256.png"),
    (512,  "icon_256x256@2x.png"),
    (512,  "icon_512x512.png"),
    (1024, "icon_512x512@2x.png")
};

string tempIconsetDir = Path.Combine(
    Path.GetTempPath(),
    $"DebugIcon_{Guid.NewGuid():N}.iconset");

Directory.CreateDirectory(tempIconsetDir);

try
{
    int srcWidth = sourceBitmap.Width;
    int srcHeight = sourceBitmap.Height;

    foreach (var (targetSize, fileName) in iconSizes)
    {
        // Calculate desired border width in target pixels
        float targetBorderPx = targetSize switch
        {
            16 => 2f,
            32 => 3f,
            _ => targetSize * (5f / 64f)
        };

        // Scale the border thickness into the source image's coordinate space
        // so that after downscaling to targetSize, the border is the exact pixel width requested.
        float scaleToSource = (float)srcWidth / targetSize;
        float sourceBorderWidth = targetBorderPx * scaleToSource;

        using var stampedSource = new SKBitmap(srcWidth, srcHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(stampedSource))
        {
            canvas.Clear(SKColors.Transparent);

            // 1. Draw the original icon onto the working copy
            canvas.DrawBitmap(sourceBitmap, 0, 0);

            // 2. Draw the caution tape border onto the copy
            DrawCautionTapeBorder(canvas, srcWidth, srcHeight, sourceBorderWidth);
        }

        // 3. Scale the stamped copy to the target icon size
        var targetInfo = new SKImageInfo(targetSize, targetSize, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var scaledBitmap = stampedSource.Resize(targetInfo, new SKSamplingOptions(SKCubicResampler.Mitchell));

        if (scaledBitmap is null)
        {
            Console.Error.WriteLine($"Error: Failed to resize bitmap for {fileName}");
            return 1;
        }

        string outPngPath = Path.Combine(tempIconsetDir, fileName);
        using var image = SKImage.FromBitmap(scaledBitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.OpenWrite(outPngPath);
        data.SaveTo(stream);
    }

    string? outputDir = Path.GetDirectoryName(outputIcnsPath);
    if (!string.IsNullOrEmpty(outputDir))
    {
        Directory.CreateDirectory(outputDir);
    }

    var startInfo = new ProcessStartInfo
    {
        FileName = iconutilPath,
        UseShellExecute = false,
        RedirectStandardError = true,
        RedirectStandardOutput = true
    };
    startInfo.ArgumentList.Add("-c");
    startInfo.ArgumentList.Add("icns");
    startInfo.ArgumentList.Add(tempIconsetDir);
    startInfo.ArgumentList.Add("-o");
    startInfo.ArgumentList.Add(outputIcnsPath);

    using var process = Process.Start(startInfo);
    if (process is null)
    {
        Console.Error.WriteLine("Error: Failed to start iconutil process.");
        return 1;
    }

    string stderr = process.StandardError.ReadToEnd();
    process.WaitForExit();

    if (process.ExitCode != 0)
    {
        Console.Error.WriteLine($"iconutil failed (exit code {process.ExitCode}): {stderr}");
        return process.ExitCode;
    }

    Console.WriteLine($"Created debug icon: {outputIcnsPath}");
    return 0;
}
finally
{
    if (Directory.Exists(tempIconsetDir))
    {
        Directory.Delete(tempIconsetDir, recursive: true);
    }
}

static void DrawCautionTapeBorder(SKCanvas canvas, int width, int height, float borderWidth)
{
    canvas.Save();

    // Clip strictly to the outer border ring using EvenOdd fill
    using var borderPath = new SKPath { FillType = SKPathFillType.EvenOdd };
    borderPath.AddRect(new SKRect(0, 0, width, height));
    borderPath.AddRect(new SKRect(
        borderWidth,
        borderWidth,
        Math.Max(borderWidth, width - borderWidth),
        Math.Max(borderWidth, height - borderWidth)));

    canvas.ClipPath(borderPath, antialias: true);

    // Base caution yellow fill
    using var yellowPaint = new SKPaint
    {
        Color = new SKColor(0xFF, 0xD6, 0x00),
        Style = SKPaintStyle.Fill,
        IsAntialias = true
    };
    canvas.DrawRect(0, 0, width, height, yellowPaint);

    // Diagonal black stripes proportioned to the border thickness
    using var blackPaint = new SKPaint
    {
        Color = new SKColor(0x18, 0x18, 0x18),
        Style = SKPaintStyle.Fill,
        IsAntialias = true
    };

    float stripeWidth = Math.Max(1f, borderWidth * 0.85f);
    float period = stripeWidth * 2f;
    float diagonal = MathF.Sqrt(width * width + height * height);

    canvas.Translate(width / 2f, height / 2f);
    canvas.RotateDegrees(-45f);

    for (float x = -diagonal; x < diagonal; x += period)
    {
        canvas.DrawRect(x, -diagonal, stripeWidth, diagonal * 2f, blackPaint);
    }

    canvas.Restore();

    // Subtle crisp inner & outer hairline separator so the tape reads cleanly over bright/dark icons
    using var hairlinePaint = new SKPaint
    {
        Color = new SKColor(0x00, 0x00, 0x00, 0x90),
        Style = SKPaintStyle.Stroke,
        StrokeWidth = Math.Max(1f, borderWidth * 0.08f),
        IsAntialias = true
    };
    canvas.DrawRect(
        borderWidth,
        borderWidth,
        Math.Max(0, width - borderWidth * 2f),
        Math.Max(0, height - borderWidth * 2f),
        hairlinePaint);
}

static string? FindExecutableInPath(string executableName)
{
    if (Path.IsPathRooted(executableName) && File.Exists(executableName))
    {
        return executableName;
    }

    string? pathEnv = Environment.GetEnvironmentVariable("PATH");
    if (string.IsNullOrWhiteSpace(pathEnv))
    {
        return null;
    }

    foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
        string candidate = Path.Combine(dir.Trim(), executableName);
        if (File.Exists(candidate))
        {
            return candidate;
        }
    }

    return null;
}

