# MvArc

MvArc is a portable Windows clipboard and screenshot tool. Copied text and screenshots hang as cards from a line at the top of the screen. Drag a card into an input field, or drag a screenshot to the desktop to save it as a file.

## Download

Download `MvArc.zip` from [Releases](https://github.com/Mingway-Lam/MvArc/releases), extract it to a folder you can write to, and run `MvArc.exe`. Use **Alt+Q** to take a screenshot. See the [English user guide](Usage.en.txt) for the other controls.

MvArc stores copied text, screenshots, and card metadata in `copy`, `screenshot`, and `library.xml` next to the executable.

## Build from source

On Windows, open PowerShell in the repository and run the .NET Framework C# compiler with the bundled artwork and manifest.

```powershell
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $compiler /nologo /target:winexe /optimize+ /codepage:65001 `
  /out:MvArc.exe /win32manifest:MvArc.manifest /win32icon:UI/MvArc.ico `
  /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
  /resource:UI/MvArc.ico,MvArc.Logo `
  /resource:UI/card.png,MvArc.CardArtwork `
  /resource:UI/spider-web.png,MvArc.ThreadArtwork `
  /resource:UI/spider.png,MvArc.SpiderArtwork `
  /resource:UI/spider-alt.png,MvArc.AlternateSpiderArtwork MvArc.cs
```

## Artwork and animation credits

The envelope and logo were generated with AI. The spider icons come from a vector icon library. I designed and hand-drew the rest of the visible interface in Adobe Photoshop. I conceived the animation effects myself without AI assistance.

## Development

MvArc was developed through vibe coding, with AI assistance in writing and refining the code.
