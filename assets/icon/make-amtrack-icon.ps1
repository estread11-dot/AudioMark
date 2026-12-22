# Значок файлов .amtrack: белый лист с загнутым уголком, на нём терракотовый скруглённый квадрат
# (цвет кнопок темы «Крем и терракота») с кремовым скрипичным ключом.
# Запуск:  powershell -ExecutionPolicy Bypass -File assets\icon\make-amtrack-icon.ps1
#          [-Sign clef|note] [-Color cream|gold] [-Out файл.ico] [-Preview файл.png]
# Запасной вариант (нота на листе) лежит в assets\icon\spare и сделан так:  -Sign note -Out spare\amtrack-note.ico
param(
    [ValidateSet('clef', 'note')][string]$Sign = 'clef',
    [ValidateSet('cream', 'gold')][string]$Color = 'cream',
    [string]$Out = 'amtrack.ico',
    [string]$Preview)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function Color-Of([string]$hex) { [System.Drawing.ColorTranslator]::FromHtml($hex) }
function New-Point([single]$x, [single]$y) { New-Object System.Drawing.PointF($x, $y) }

# Ключ на самых мелких значках (16–24 точки) нарисован по точкам: из контура он там расплывается.
$Tiny = @(
    '...#.'
    '..#.#'
    '..##.'
    '.##..'
    '##.#.'
    '#.###'
    '#.#.#'
    '.###.'
    '..#..'
    '.##..')

# Белый лист с загнутым уголком: (l, t) — (r, b) линии контура.
function Draw-Page($g, [single]$l, [single]$t, [single]$r, [single]$b, [single]$fold, [single]$round, [single]$line) {
    $d = [single](2 * $round)
    $page = New-Object System.Drawing.Drawing2D.GraphicsPath
    $page.AddArc($l, $t, $d, $d, 180, 90)
    $page.AddLine((New-Point ($l + $round) $t), (New-Point ($r - $fold) $t))
    $page.AddLine((New-Point ($r - $fold) $t), (New-Point $r ($t + $fold)))
    $page.AddArc(($r - $d), ($b - $d), $d, $d, 0, 90)
    $page.AddArc($l, ($b - $d), $d, $d, 90, 90)
    $page.CloseFigure()
    $fill = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Point 0 ($t - 1)), (New-Point 0 ($b + 1)), (Color-Of '#FFFFFF'), (Color-Of '#F5F3EE'))
    $pen = New-Object System.Drawing.Pen((Color-Of '#A8A49A'), $line)
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.FillPath($fill, $page)
    $g.DrawPath($pen, $page)
    $corner = [System.Drawing.PointF[]]@((New-Point ($r - $fold) $t), (New-Point ($r - $fold) ($t + $fold)), (New-Point $r ($t + $fold)))
    $flap = New-Object System.Drawing.SolidBrush((Color-Of '#E6E3DA'))
    $g.FillPolygon($flap, $corner)
    $g.DrawPolygon($pen, $corner)
    $flap.Dispose(); $fill.Dispose(); $pen.Dispose(); $page.Dispose()
}

# Скруглённый квадрат цвета кнопок.
function Draw-Tile($g, [single]$x, [single]$y, [single]$s) {
    $d = [single](0.46 * $s)
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc(($x + $s - $d), $y, $d, $d, 270, 90)
    $p.AddArc(($x + $s - $d), ($y + $s - $d), $d, $d, 0, 90)
    $p.AddArc($x, ($y + $s - $d), $d, $d, 90, 90)
    $p.CloseFigure()
    $fill = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Point 0 ($y - 1)), (New-Point 0 ($y + $s + 1)), (Color-Of '#DF8263'), (Color-Of '#BD5836'))
    $g.FillPath($fill, $p)
    $fill.Dispose(); $p.Dispose()
}

# Кисть для знака: кремовая ровная или золотистая с переливом сверху вниз.
function New-SignBrush([string]$color, [single]$top, [single]$height) {
    if ($color -eq 'cream') { return New-Object System.Drawing.SolidBrush((Color-Of '#FCFAF4')) }
    $b = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Point 0 ($top - 1)), (New-Point 0 ($top + $height + 1)), (Color-Of '#FFF6CF'), (Color-Of '#F5B03F'))
    $blend = New-Object System.Drawing.Drawing2D.ColorBlend(4)
    $blend.Colors = [System.Drawing.Color[]]@((Color-Of '#FFF6CF'), (Color-Of '#FFD56A'), (Color-Of '#FFE9A6'), (Color-Of '#F5B03F'))
    $blend.Positions = [single[]]@(0, 0.38, 0.66, 1)
    $b.InterpolationColors = $blend
    return $b
}

# Скрипичный ключ внутри квадрата (x, y, s).
function Draw-Clef($g, [string]$color, [single]$x, [single]$y, [single]$s) {
    $glyph = New-Object System.Drawing.Drawing2D.GraphicsPath
    $family = New-Object System.Drawing.FontFamily('Segoe UI Symbol')
    $glyph.AddString([char]::ConvertFromUtf32(0x1D11E), $family, 0, 100, (New-Point 0 0), [System.Drawing.StringFormat]::GenericTypographic)
    $b = $glyph.GetBounds()
    $share = if ($s -le 34) { 0.86 } else { 0.8 }      # на мелких значках ключ крупнее
    $scale = ($share * $s) / $b.Height
    $m = New-Object System.Drawing.Drawing2D.Matrix
    $m.Translate([single]($x + $s / 2 - ($b.X + $b.Width / 2) * $scale), [single]($y + $s / 2 - ($b.Y + $b.Height / 2) * $scale))
    $m.Scale([single]$scale, [single]$scale)
    $glyph.Transform($m)
    $top = $y + $s * (1 - $share) / 2
    $weight = [single]($s * $(if ($s -le 34) { 0.045 } elseif ($s -le 70) { 0.032 } else { 0.024 }))   # утолщение штриха
    if ($s -gt 34) {
        # мягкая тень: ключ чуть приподнят над квадратом
        $shadow = $glyph.Clone()
        $down = New-Object System.Drawing.Drawing2D.Matrix
        $down.Translate([single]($s * 0.012), [single]($s * 0.022))
        $shadow.Transform($down)
        $dark = [System.Drawing.Color]::FromArgb(80, 96, 34, 12)
        $sb = New-Object System.Drawing.SolidBrush($dark)
        $sp = New-Object System.Drawing.Pen($dark, $weight)
        $sp.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
        $g.DrawPath($sp, $shadow); $g.FillPath($sb, $shadow)
        $sb.Dispose(); $sp.Dispose(); $shadow.Dispose()
    }
    $brush = New-SignBrush $color $top ($share * $s)
    $pen = New-Object System.Drawing.Pen($brush, $weight)
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawPath($pen, $glyph)
    $g.FillPath($brush, $glyph)
    $pen.Dispose(); $brush.Dispose(); $glyph.Dispose(); $family.Dispose()
}

# Восьмая нота внутри квадрата (x, y, s): размеры заданы в сотых долях квадрата.
function Draw-Note($g, [string]$color, [single]$x, [single]$y, [single]$s) {
    $u = $s / 100.0
    $brush = New-SignBrush $color $y $s
    function P([single]$px, [single]$py) { New-Point ($x + $px * $u) ($y + $py * $u) }
    $state = $g.Save()                                   # наклонённая головка
    $g.TranslateTransform([single]($x + 39 * $u), [single]($y + 70 * $u))
    $g.RotateTransform(-20)
    $g.FillEllipse($brush, [single](-16 * $u), [single](-12 * $u), [single](32 * $u), [single](24 * $u))
    $g.Restore($state)
    $g.FillRectangle($brush, [single]($x + 47.8 * $u), [single]($y + 20 * $u), [single]([math]::Max(1, 7 * $u)), [single](49 * $u))
    $flag = New-Object System.Drawing.Drawing2D.GraphicsPath
    $flag.AddBezier((P 54 20), (P 57 33), (P 77 35), (P 76 53))
    $flag.AddBezier((P 76 53), (P 75.5 60), (P 73 65), (P 70 68))
    $flag.AddBezier((P 70 68), (P 73 56), (P 68 46), (P 54 43))
    $flag.CloseFigure()
    $g.FillPath($brush, $flag)
    $flag.Dispose(); $brush.Dispose()
}

function New-Icon([string]$sign, [string]$color, [int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # лист и квадрат на нём; на мелких значках — по целым пикселям
    $small = @{
        16 = @{ L = 1;  R = 15; Fold = 4; X = 3; Y = 5; S = 10 }
        20 = @{ L = 2;  R = 18; Fold = 5; X = 4; Y = 6; S = 12 }
        24 = @{ L = 3;  R = 21; Fold = 6; X = 5; Y = 8; S = 14 }
        32 = @{ L = 4;  R = 28; Fold = 8; X = 6; Y = 9; S = 20 }
    }[$size]
    if ($small) {
        Draw-Page $g ($small.L + 0.5) 0.5 ($small.R - 0.5) ($size - 0.5) $small.Fold 1.5 1
        $x = $small.X; $y = $small.Y; $side = $small.S
    }
    else {
        $k = $size / 256.0
        Draw-Page $g (36 * $k) (6 * $k) (220 * $k) (250 * $k) (58 * $k) (15 * $k) ([math]::Max(1.2, 6 * $k))
        $x = 54 * $k; $y = 84 * $k; $side = 148 * $k
    }
    Draw-Tile $g $x $y $side

    if ($sign -eq 'note') { Draw-Note $g $color $x $y $side }
    elseif ($size -le 24) {
        $brush = New-Object System.Drawing.SolidBrush((Color-Of $(if ($color -eq 'gold') { '#FFE9A8' } else { '#FCFAF4' })))
        $left = $x + [math]::Floor(($side - $Tiny[0].Length) / 2)
        $top = $y + [math]::Floor(($side - $Tiny.Count) / 2)
        for ($row = 0; $row -lt $Tiny.Count; $row++) {
            for ($col = 0; $col -lt $Tiny[$row].Length; $col++) {
                if ($Tiny[$row][$col] -eq '#') { $g.FillRectangle($brush, [single]($left + $col), [single]($top + $row), 1, 1) }
            }
        }
        $brush.Dispose()
    }
    else { Draw-Clef $g $color $x $y $side }
    $g.Dispose()
    return $bmp
}

# ---------- запись .ico: мелкие размеры в виде DIB, 256 — в PNG ----------
function Get-DibBytes($bmp) {
    $n = $bmp.Width
    $rect = New-Object System.Drawing.Rectangle(0, 0, $n, $n)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $pixels = New-Object byte[] ($n * $n * 4)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    $bmp.UnlockBits($data)
    $maskRow = [int]([math]::Floor(($n + 31) / 32) * 4)
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($ms)
    $w.Write([int]40); $w.Write([int]$n); $w.Write([int](2 * $n)); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]0); $w.Write([int]($pixels.Length + $maskRow * $n)); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($y = $n - 1; $y -ge 0; $y--) { $w.Write($pixels, $y * $n * 4, $n * 4) }
    $w.Write((New-Object byte[] ($maskRow * $n)))
    $w.Flush()
    return , $ms.ToArray()
}

function Write-Ico([string]$sign, [string]$color, [string]$path) {
    $sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
    $blobs = @{}
    foreach ($n in $sizes) {
        $bmp = New-Icon $sign $color $n
        if ($n -eq 256) {
            $ms = New-Object System.IO.MemoryStream
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            $blobs[$n] = $ms.ToArray()
        }
        else { $blobs[$n] = Get-DibBytes $bmp }
        $bmp.Dispose()
    }
    $fs = [System.IO.File]::Create($path)
    $w = New-Object System.IO.BinaryWriter($fs)
    $w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    foreach ($n in $sizes) {
        $side = [byte]($n % 256)
        $w.Write($side); $w.Write($side); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$blobs[$n].Length); $w.Write([int]$offset)
        $offset += $blobs[$n].Length
    }
    foreach ($n in $sizes) { $w.Write([byte[]]$blobs[$n]) }
    $w.Close()
}

$path = [System.IO.Path]::Combine($PSScriptRoot, $Out)
New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
Write-Ico $Sign $Color $path
"Значок записан: $path ($Sign, $Color)"

# ---------- лист для просмотра: крупно и так, как в списке файлов ----------
if ($Preview) {
    $sheet = New-Object System.Drawing.Bitmap(420, 330)
    $g = [System.Drawing.Graphics]::FromImage($sheet)
    $g.Clear([System.Drawing.Color]::White)
    $big = New-Icon $Sign $Color 196
    $g.DrawImage($big, 112, 14, 196, 196)
    $x = 100
    foreach ($n in 64, 48, 32, 24, 16) {
        $icon = New-Icon $Sign $Color $n
        $g.DrawImage($icon, $x, (288 - $n), $n, $n)
        $x += $n + 14
    }
    $g.Dispose()
    $sheet.Save($Preview, [System.Drawing.Imaging.ImageFormat]::Png)
    "Просмотр: $Preview"
}
