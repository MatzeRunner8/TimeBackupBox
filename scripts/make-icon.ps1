<#
.SYNOPSIS
  Zeichnet das App-Icon neu und schreibt es als .ico (PNG-Einträge 16–256 px).
.DESCRIPTION
  Türkises Zifferblatt mit Zeigern, umlaufend ein oranger Pfeil gegen den Uhrzeigersinn („zurück in der Zeit“),
  freistehend ohne Kachel. Jede Größe wird eigens gezeichnet; die kleinsten ohne Stundenstriche und mit dickeren
  Linien, damit das Motiv auch mit 16 px im Infobereich klar bleibt. Gezeichnet wird auf einer 256er-Fläche mit
  y nach oben, vierfach überabgetastet und dann hochwertig verkleinert.
.PARAMETER Out
  Ziel-.ico (Standard: src\TimeBackupBox\app.ico).
.PARAMETER PngDir
  Optional: legt dort zusätzlich icon_<Größe>.png ab.
#>
param([string]$Out = (Join-Path $PSScriptRoot '..\src\TimeBackupBox\app.ico'), [string]$PngDir)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static class TbbIcon
{
    static readonly Color TealLight = Color.FromRgb(115, 217, 227), TealDark = Color.FromRgb(77, 184, 219);
    static readonly Color Ink = Color.FromRgb(18, 33, 66), White = Colors.White, Orange = Color.FromRgb(250, 140, 20);

    static Pen P(Color c, double w) { return new Pen(new SolidColorBrush(c), w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }; }
    static Point Polar(Point c, double r, double a) { return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a)); }

    public static byte[] Render(int size)
    {
        const int ss = 4;
        int px = size * ss;
        Func<double, double, double> w = (units, minPx) => Math.Max(units, minPx * 256.0 / size);
        bool small = size <= 24;
        var c = new Point(128, 128);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(px / 256.0, px / 256.0));
            dc.PushTransform(new MatrixTransform(1, 0, 0, -1, 0, 256));          // y nach oben wie im Entwurf
            dc.PushTransform(new MatrixTransform(0.86, 0, 0, 0.86, 128 * 0.14, 128 * 0.14)); // Rand für Pfeilspitze

            // Pfeil-Bogen: von „1 Uhr“ gegen den Uhrzeigersinn fast ganz herum, Lücke oben rechts.
            double arcR = small ? 104 : 108, arcW = w(small ? 30 : 22, 2.4);
            double start = 60 * Math.PI / 180, end = (360 + 20) * Math.PI / 180 - 0.35;
            var arc = new StreamGeometry();
            using (var g = arc.Open())
            {
                g.BeginFigure(Polar(c, arcR, start), false, false);
                g.ArcTo(Polar(c, arcR, end), new Size(arcR, arcR), 0, end - start > Math.PI, SweepDirection.Clockwise, true, false);
            }
            arc.Freeze();
            dc.DrawGeometry(null, P(Ink, arcW + w(10, 1.2)), arc);
            dc.DrawGeometry(null, P(Orange, arcW), arc);

            // Pfeilspitze am Bogenende
            var tip = Polar(c, arcR, end);
            var dir = new Vector(-Math.Sin(end), Math.Cos(end));
            var nrm = new Vector(Math.Cos(end), Math.Sin(end));
            double len = small ? 58 : 50, half = small ? 40 : 34;
            var head = new StreamGeometry();
            using (var g = head.Open())
            {
                g.BeginFigure(tip + dir * len, true, true);
                g.LineTo(tip + nrm * half, true, true);
                g.LineTo(tip - nrm * half, true, true);
            }
            head.Freeze();
            dc.DrawGeometry(null, P(Ink, w(10, 1.2)), head);
            dc.DrawGeometry(new SolidColorBrush(Orange), null, head);

            // Zifferblatt
            double faceR = small ? 74 : 80;
            var grad = new LinearGradientBrush(TealLight, TealDark, new Point(128, 210), new Point(128, 46)) { MappingMode = BrushMappingMode.Absolute };
            dc.DrawEllipse(grad, null, c, faceR, faceR);
            dc.DrawEllipse(null, P(Ink, w(10, 1.3)), c, faceR, faceR);

            if (size >= 48)
            {
                var tick = P(White, w(9, 1));
                for (int k = 0; k < 4; k++)
                {
                    double a = k * Math.PI / 2;
                    dc.DrawLine(tick, Polar(c, faceR - 12, a), Polar(c, faceR - 26, a));
                }
            }
            // Zeiger: Minute auf 12, Stunde auf 10
            var hand = P(Ink, w(small ? 20 : 16, 2));
            dc.DrawLine(hand, c, Polar(c, faceR * 0.72, Math.PI / 2));
            dc.DrawLine(hand, c, Polar(c, faceR * 0.5, 150 * Math.PI / 180));
            double hub = w(14, 1.5);
            dc.DrawEllipse(new SolidColorBrush(Ink), null, c, hub, hub);
        }
        var big = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
        big.Render(dv);

        var shrink = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(shrink, BitmapScalingMode.HighQuality);
        using (var dc = shrink.RenderOpen()) dc.DrawImage(big, new Rect(0, 0, size, size));
        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(shrink);

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using (var ms = new MemoryStream()) { enc.Save(ms); return ms.ToArray(); }
    }

    /// <summary>Packt PNG-Einträge in eine .ico-Datei.</summary>
    public static void WriteIco(string path, int[] sizes, byte[][] pngs)
    {
        using (var bw = new BinaryWriter(File.Create(path)))
        {
            bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                byte dim = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
                bw.Write(dim); bw.Write(dim); bw.Write((byte)0); bw.Write((byte)0);
                bw.Write((ushort)1); bw.Write((ushort)32); bw.Write(pngs[i].Length); bw.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var p in pngs) bw.Write(p);
        }
    }
}
'@ -ReferencedAssemblies PresentationCore, WindowsBase, System.Xaml

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) { , [TbbIcon]::Render($s) }
if ($PngDir) {
    New-Item -ItemType Directory -Force $PngDir | Out-Null
    for ($i = 0; $i -lt $sizes.Count; $i++) { [IO.File]::WriteAllBytes((Join-Path $PngDir "icon_$($sizes[$i]).png"), $pngs[$i]) }
}
[TbbIcon]::WriteIco([IO.Path]::GetFullPath($Out), [int[]]$sizes, [byte[][]]$pngs)
Write-Host "Icon geschrieben: $Out"
