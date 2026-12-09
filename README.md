# MvArc

MvArc is a portable Windows clipboard and screenshot tool. Copied text and screenshots hang as cards from a line at the top of the screen. Drag a card into an input field, or drag a screenshot to the desktop to save it as a file.

MvArc 是一个便携式 Windows 剪贴板和截图工具。复制的文字和截图会变成挂在屏幕顶端的卡片。可以将卡片拖入输入框，也可以把截图拖到桌面保存。

## Download / 下载

Download `MvArc.zip` from [Releases](https://github.com/Mingway-Lam/MvArc/releases), extract it to a folder you can write to, and run `MvArc.exe`. Use **Alt+Q** to take a screenshot. See the [English user guide](Usage.en.txt) for the other controls.

从 [Releases](https://github.com/Mingway-Lam/MvArc/releases) 下载 `MvArc.zip`，解压到可写的文件夹并运行 `MvArc.exe`。按 **Alt+Q** 截图。可在卡片菜单中编辑、归档或删除卡片，也可右击蛛网查看归档、隐藏或退出。

MvArc stores copied text, screenshots, and card metadata in `copy`, `screenshot`, and `library.xml` next to the executable. / 复制的文字、截图与卡片信息保存在程序旁边的 `copy`、`screenshot` 和 `library.xml` 中。

## Build from source / 从源码构建

On Windows, open PowerShell in the repository and run the .NET Framework C# compiler with the bundled artwork and manifest.

```powershell
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $compiler /nologo /target:winexe /optimize+ /codepage:65001 `
  /out:MvArc.exe /win32manifest:MvArc.manifest /win32icon:UI/MvArc.ico `
  /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
  /resource:UI/MvArc.ico,MvArc.Logo `
  /resource:UI/card.png,MvArc.CardArtwork `
  /resource:UI/蜘蛛丝.png,MvArc.ThreadArtwork `
  /resource:UI/spider.png,MvArc.SpiderArtwork `
  /resource:UI/spider-alt.png,MvArc.AlternateSpiderArtwork MvArc.cs
```

## Artwork and animation credits

The envelope and logo were generated with AI. The spider icons come from a vector icon library. I designed and hand-drew the rest of the visible interface in Adobe Photoshop. I conceived the animation effects myself without AI assistance.
