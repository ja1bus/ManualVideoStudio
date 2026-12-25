using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ManualVideoStudio.Core.Export;
using ManualVideoStudio.Core.FFmpeg;
using ManualVideoStudio.Core.Models;
using ManualVideoStudio.Imaging;

namespace ManualVideoStudio.IntegrationTests;

/// <summary>
/// 動画に重ねる図形（v1.6）を実 ffmpeg で書き出して確認する。テスト動画は 640x360・12 秒（0～3 秒 testsrc2 / 3～9 秒 紺 / 9～12 秒 testsrc2）。
/// 書き出した動画から 1 コマを切り出し、図形の色・モザイクのマス・表示時間を画素で調べる。
/// </summary>
public sealed class ShapeIntegrationTests(MediaFixture fx) : IClassFixture<MediaFixture>
{
    private string Ffmpeg => fx.Location.Ffmpeg.Path!;

    private sealed record Bgra(byte[] Data, int W, int H)
    {
        public (int R, int G, int B) At(int x, int y) { int i = (y * W + x) * 4; return (Data[i + 2], Data[i + 1], Data[i]); }
    }

    private static readonly ShapeGroup Rectangle = new()
    {
        Start = 3.5, End = 8, ImageWidth = 640, ImageHeight = 360,
        Shapes =
        [
            new RectangleAnnotation { X = 100, Y = 100, Width = 200, Height = 100, Color = AnnotationColor.Red, StrokeWidth = 6 },
            new LineAnnotation { X1 = 360, Y1 = 300, X2 = 600, Y2 = 300, Color = AnnotationColor.Blue, StrokeWidth = 6 },
        ],
    };

    private static readonly ShapeGroup Mosaic = new()
    {
        Start = 0, End = 2, ImageWidth = 640, ImageHeight = 360,
        Shapes = [new MosaicAnnotation { X = 96, Y = 96, Width = 160, Height = 64, BlockSize = 16 }],
    };

    private static async Task<VideoShapeLayers> LayersAsync(params ShapeGroup[] groups)
    {
        VideoShapeLayers? layers = null;
        await StaThread.RunAsync(() => layers = ShapeOverlayRenderer.Build(groups, 640, 360));
        return layers!;
    }

    private async Task<Bgra> FrameAsync(string video, double time)
    {
        var png = Path.Combine(fx.Dir, $"frame-{Guid.NewGuid():N}");
        var svc = new FrameExtractionService(fx.Runner, Path.Combine(fx.Dir, "cache-shape"));
        await svc.ExtractAsync(Ffmpeg, video, time, png, ImageFormat.Png, 2, 0, default);
        using var stream = File.OpenRead(png);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var bmp = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var px = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
        bmp.CopyPixels(px, bmp.PixelWidth * 4, 0);
        return new Bgra(px, bmp.PixelWidth, bmp.PixelHeight);
    }

    private static bool IsRed((int R, int G, int B) c) => c.R > 170 && c.G < 90 && c.B < 90;
    private static bool IsBlue((int R, int G, int B) c) => c.B > 150 && c.R < 80;

    /// <summary>範囲内の各マス（16px）の内側が 1 色か（圧縮の誤差は許容）。</summary>
    private static bool BlocksAreFlat(Bgra f, int x0, int y0, int w, int h, int block = 16, int tol = 24)
    {
        for (int by = y0; by + block <= y0 + h; by += block)
            for (int bx = x0; bx + block <= x0 + w; bx += block)
            {
                var c = f.At(bx + block / 2, by + block / 2);
                for (int y = by + 4; y < by + block - 4; y++)
                    for (int x = bx + 4; x < bx + block - 4; x++)
                    {
                        var p = f.At(x, y);
                        if (Math.Abs(p.R - c.R) > tol || Math.Abs(p.G - c.G) > tol || Math.Abs(p.B - c.B) > tol) return false;
                    }
            }
        return true;
    }

    private async Task<string> ExportMp4Async(string name, IReadOnlyList<CutSegment> cuts, VideoShapeLayers layers, IReadOnlyList<SubtitleSegment>? subs = null)
    {
        var output = Path.Combine(fx.Dir, name);
        await new VideoExportService(fx.Runner).ExportAsync(new VideoExportRequest(Ffmpeg, fx.Capabilities.MajorVersion, fx.VideoPath, fx.Metadata,
            cuts, output, new VideoEncodeOptions { Preset = "ultrafast" }, subs, new SubtitleStyle(), Shapes: layers), null, CancellationToken.None);
        Assert.True(File.Exists(output));
        return output;
    }

    [Fact]
    public async Task Mp4WithoutCutsShowsShapesOnlyDuringTheirTime()
    {
        var output = await ExportMp4Async("図形 編集なし.mp4", [], await LayersAsync(Rectangle, Mosaic));

        var during = await FrameAsync(output, 5);
        Assert.True(IsRed(during.At(200, 100)), $"赤枠 {during.At(200, 100)}");
        Assert.True(IsBlue(during.At(480, 300)), $"青い直線 {during.At(480, 300)}");
        Assert.False(IsRed(during.At(200, 150)), "四角の中は塗らない");

        var after = await FrameAsync(output, 8.5);
        Assert.False(IsRed(after.At(200, 100)), $"表示時間の後 {after.At(200, 100)}");

        // モザイク（0～2 秒）: 1 秒ではマス単位の 1 色、2.5 秒（表示時間の後）では元の模様。
        Assert.True(BlocksAreFlat(await FrameAsync(output, 1), 96, 96, 160, 64), "モザイクがかかっていない");
        Assert.False(BlocksAreFlat(await FrameAsync(output, 2.5), 96, 96, 160, 64), "表示時間の後もモザイクが残っている");
    }

    /// <summary>1 コマを yuv420p の生データで取り出す（RGB への変換で色差がぼけないように）。</summary>
    private async Task<byte[]> Yuv420FrameAsync(string video, double time)
    {
        var raw = Path.Combine(fx.Dir, $"yuv-{Guid.NewGuid():N}");
        var r = await fx.Runner.RunAsync(new ProcessRequest(Ffmpeg, ["-hide_banner", "-nostdin", "-v", "error", "-y",
            "-ss", time.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", video, "-frames:v", "1", "-pix_fmt", "yuv420p", "-f", "rawvideo", raw]));
        Assert.True(r.Succeeded, r.ErrorTail());
        return File.ReadAllBytes(raw);
    }

    /// <summary>
    /// 範囲（左上は偶数）のマスごとに、輝度・色差の各面が 1 つの値だけか（許容差 0）。マスの境目が色差 1 画素の途中に来る所は、その画素だけ除く。
    /// </summary>
    private static string? FindUnevenCell(byte[] yuv, int w, int h, int x0, int y0, int rw, int rh, int block)
    {
        int cw = (w + 1) / 2, ch = (h + 1) / 2;
        Assert.Equal(w * h + 2 * cw * ch, yuv.Length);
        foreach (var (name, offset, stride, k) in new[] { ("Y", 0, w, 1), ("U", w * h, cw, 2), ("V", w * h + cw * ch, cw, 2) })
        {
            var seen = new Dictionary<(int, int), byte>();
            for (int y = 0; y * k < rh; y++)
                for (int x = 0; x * k < rw; x++)
                {
                    int cx = x * k / block, cy = y * k / block;
                    if ((x * k + k - 1) / block != cx || (y * k + k - 1) / block != cy) continue;
                    var v = yuv[offset + (y0 / k + y) * stride + x0 / k + x];
                    if (!seen.TryAdd((cx, cy), v) && seen[(cx, cy)] != v) return $"{name} マス({cx},{cy}) 画素({x},{y}): {seen[(cx, cy)]} と {v}";
                }
        }
        return null;
    }

    /// <summary>
    /// モザイクのマスは輝度・色差とも完全に 1 色で、境目がそろう（v1.22.2。FFmpeg 9.1 で色だけ半マスずれた）。
    /// 奇数の位置・大きさ・マス、画面の端、複数、カットと字幕の併用を、可逆（CRF 0）で書き出して許容差なしで調べる。範囲外の画素は元の映像と同じ。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MosaicCellsAreUniformInLumaAndChroma(bool cutAndSubtitles)
    {
        var layers = new VideoShapeLayers([],
        [
            new ShapeMosaic(0, 2, 96, 96, 160, 64, 16),
            new ShapeMosaic(0, 2, 301, 97, 99, 63, 19),
            new ShapeMosaic(0, 2, 0, 0, 55, 53, 21),
            new ShapeMosaic(0, 2, 601, 201, 39, 45, 17),
        ]);
        var output = Path.Combine(fx.Dir, $"モザイク {cutAndSubtitles}.mp4");
        await new VideoExportService(fx.Runner).ExportAsync(new VideoExportRequest(Ffmpeg, fx.Capabilities.MajorVersion, fx.VideoPath, fx.Metadata,
            cutAndSubtitles ? [new CutSegment { Start = 3, End = 9, Action = SegmentAction.Remove }] : [], output,
            new VideoEncodeOptions { Preset = "ultrafast", Crf = 0 },
            cutAndSubtitles ? [new SubtitleSegment { Start = 0, End = 2, Text = "字幕" }] : null, new SubtitleStyle(), Shapes: layers), null, CancellationToken.None);

        var frame = await Yuv420FrameAsync(output, 1);
        (int X, int Y, int W, int H, int B)[] regions = [(96, 96, 160, 64, 16), (300, 96, 100, 64, 19), (0, 0, 56, 54, 21), (600, 200, 40, 46, 17)];
        foreach (var r in regions)
            Assert.Null(FindUnevenCell(frame, 640, 360, r.X, r.Y, r.W, r.H, r.B));

        var source = await Yuv420FrameAsync(fx.VideoPath, 1);
        for (int y = 0; y < 280; y++) // 字幕は下の方だけに出る
            for (int x = 0; x < 640; x++)
            {
                if (regions.Any(r => x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H)) continue;
                int c = (y / 2) * 320 + x / 2;
                if (source[y * 640 + x] != frame[y * 640 + x] || source[640 * 360 + c] != frame[640 * 360 + c] || source[640 * 360 * 5 / 4 + c] != frame[640 * 360 * 5 / 4 + c])
                    Assert.Fail($"範囲外の画素が変わった ({x},{y})");
            }
        var meta = await new MediaMetadataService(fx.Runner).ProbeAsync(fx.Location.Ffprobe.Path!, output);
        Assert.Equal("yuv420p", meta.PixelFormat);
    }

    /// <summary>幅・高さが奇数の映像の GIF で、右下の端に接するモザイクが最後の 1px まで届く（v1.22.2）。</summary>
    [Fact]
    public async Task GifMosaicReachesOddFrameEdge()
    {
        // 端の列・行だけ明るい白、ほかは黒の 321x181。モザイクが届いていれば、端もマスの平均（暗い灰色）になる。
        var input = Path.Combine(fx.Dir, "奇数.mkv");
        var made = await fx.Runner.RunAsync(new ProcessRequest(Ffmpeg, ["-hide_banner", "-nostdin", "-y", "-f", "lavfi",
            "-i", "color=c=black:s=640x360:r=10:d=1", "-vf", "format=yuv444p,crop=321:181:0:0:exact=1,drawbox=x=320:y=0:w=1:h=181:color=white:t=fill,drawbox=x=0:y=180:w=321:h=1:color=white:t=fill",
            "-c:v", "libx264", "-qp", "0", "-pix_fmt", "yuv444p", input]));
        Assert.True(made.Succeeded, made.ErrorTail());
        var meta = await new MediaMetadataService(fx.Runner).ProbeAsync(fx.Location.Ffprobe.Path!, input);
        Assert.Equal((321, 181), (meta.Width, meta.Height));
        var output = Path.Combine(fx.Dir, "奇数.gif");
        await new GifExportService(fx.Runner).ExportAsync(new GifExportRequest(Ffmpeg, fx.Capabilities.MajorVersion, input, meta,
            [], [], new SubtitleStyle(), GifQuality.Standard, output, Shapes: new VideoShapeLayers([], [new ShapeMosaic(0, 1, 280, 140, 41, 41, 16)])), null, CancellationToken.None);
        await StaThread.RunAsync(() =>
        {
            using var stream = File.OpenRead(output);
            var bmp = new FormatConvertedBitmap(new GifBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0], PixelFormats.Bgra32, null, 0);
            Assert.Equal((321, 181), (bmp.PixelWidth, bmp.PixelHeight));
            byte Green(int x, int y) { var p = new byte[4]; bmp.CopyPixels(new Int32Rect(x, y, 1, 1), p, 4, 0); return p[1]; }
            Assert.True(Green(320, 50) > 200, $"モザイクの外の端は白いまま {Green(320, 50)}");
            Assert.True(Green(320, 150) < 120, $"右端にモザイクが届いていない {Green(320, 150)}");
            Assert.True(Green(290, 180) < 120, $"下端にモザイクが届いていない {Green(290, 180)}");
        });
    }

    [Fact]
    public async Task Mp4WithCutUsesOutputTimeAndKeepsSubtitlesOnTop()
    {
        // 3～9 秒（紺）を削除 → 出力 6 秒。図形は出力 3.5～5 秒（元動画 9.5～11 秒）に出す。
        var group = new ShapeGroup
        {
            Start = 3.5, End = 5, ImageWidth = 640, ImageHeight = 360,
            Shapes = [new RectangleAnnotation { X = 20, Y = 20, Width = 600, Height = 320, Color = AnnotationColor.Red, StrokeWidth = 6 }],
        };
        var subs = new[] { new SubtitleSegment { Start = 3.5, End = 5, Text = "字幕" } };
        var output = await ExportMp4Async("図形 カットあり.mp4", [new CutSegment { Start = 3, End = 9, Action = SegmentAction.Remove }],
            await LayersAsync(group), subs);
        var meta = await new MediaMetadataService(fx.Runner).ProbeAsync(fx.Location.Ffprobe.Path!, output);
        Assert.Equal(6, meta.Duration, 0.15);
        Assert.True(IsRed((await FrameAsync(output, 4)).At(320, 20)));
        Assert.False(IsRed((await FrameAsync(output, 2)).At(320, 20)));
        Assert.False(IsRed((await FrameAsync(output, 5.5)).At(320, 20)));
    }

    [Fact]
    public async Task GifIncludesShapes()
    {
        var group = new ShapeGroup
        {
            Start = 0, End = 12, ImageWidth = 640, ImageHeight = 360,
            Shapes = [new RectangleAnnotation { X = 100, Y = 100, Width = 200, Height = 100, Color = AnnotationColor.Red, StrokeWidth = 6 }],
        };
        var output = Path.Combine(fx.Dir, "図形.gif");
        var result = await new GifExportService(fx.Runner).ExportAsync(new GifExportRequest(Ffmpeg, fx.Capabilities.MajorVersion, fx.VideoPath, fx.Metadata,
            [], [], new SubtitleStyle(), GifQuality.Standard, output, Shapes: await LayersAsync(group, Mosaic)), null, CancellationToken.None);
        Assert.True(result.FileSize > 0);
        await StaThread.RunAsync(() =>
        {
            using var stream = File.OpenRead(output);
            var first = new GifBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var bmp = new FormatConvertedBitmap(first, PixelFormats.Bgra32, null, 0);
            // 標準の GIF は幅 1280px まで縮小しないため、元の大きさのまま。
            Assert.Equal((640, 360), (bmp.PixelWidth, bmp.PixelHeight));
            var px = new byte[4];
            bmp.CopyPixels(new Int32Rect(200, 100, 1, 1), px, 4, 0);
            Assert.True(px[2] > 170 && px[1] < 90 && px[0] < 90, $"GIF の赤枠 R{px[2]} G{px[1]} B{px[0]}");
        });
    }
}
