# Chroma Forever

**Native, zero-dependency Windows chroma keyer and seamless GIF loop detector.**

[![Release](https://img.shields.io/github/v/release/BlackwellArchitecture/Chroma-Forever?style=flat-square&color=2AA198)](https://github.com/BlackwellArchitecture/Chroma-Forever/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-073642?style=flat-square)](https://github.com/BlackwellArchitecture/Chroma-Forever/releases/latest)
[![License](https://img.shields.io/github/license/BlackwellArchitecture/Chroma-Forever?style=flat-square&color=073642)](LICENSE)

Chroma Forever removes green, blue, magenta, or custom solid backgrounds from screenshots and animated GIFs, detects seamless repeating animation loops across all CPU cores, auto-crops wasted transparent canvas space, and exports crisp transparent PNGs and GIFs — all in a single ~72 KB native executable.

---

## Demo

![Chroma Forever UI playing a detected seamless loop](assets/chroma-forever-demo.gif)

### Sample Transparent Loop Outputs

All examples below were keyed from raw green-screen GIF recordings, auto-looped (`Detect Loop`), auto-cropped (`Remove extra space`), and exported directly by Chroma Forever:

| Character Loop (87f, 91% match) | Winged Loop (35f) | Duo Walk Loop (131f) |
| :---: | :---: | :---: |
| ![Avatar Loop](assets/output-avatar.gif) | ![Pumpkin Loop](assets/output-pumpkin.gif) | ![Duo Loop](assets/output-duo.gif) |

---

## Features

- **Auto Chroma Key** — Preset Green / Blue / Magenta or eyedropper color pick, with real-time **Key Intensity**, **Edge Smoothness**, **Spill Suppression**, and **Edge Choke** controls.
- **Photoshop-Style Manual Refinement** — **Magic Wand** (flood remove), **Color Select** (global color remove), **Erase Brush**, and **Restore Brush** with adjustable tolerance, brush size, and full Undo/Redo (`Ctrl+Z` / `Ctrl+Y`).
- **Multi-Threaded Seamless Loop Detection** — Automatically finds the cleanest repeating cycle (`1x Cycle` mode + ranked alternative candidates) in milliseconds, with manual `Start` / `End` frame trimming.
- **Auto-Crop Canvas (`Remove extra space`)** — Computes the tight union bounding box across every frame in the loop and shows a live dashed crop preview.
- **Smart Export & Live Size Estimator** — Resolution downscaling (`20%–100%` + quick presets), 4 GIF compression presets (`None / Lossless`, `Light`, `Medium`, `Heavy`), real-time estimated output file size, and parallel LZW GIF encoding.
- **Instant Workflow** — Drag & drop images/GIFs directly into the window, paste screenshots with `Ctrl+V`, hold **Hold: Compare** to inspect the original frame, or copy any keyed frame straight to the clipboard as PNG.

---

## Setup & Installation

### Option 1: Download Prebuilt `.exe` (Recommended)

1. Download `ChromaForever.exe` from the [Latest Release](https://github.com/BlackwellArchitecture/Chroma-Forever/releases/latest).
2. Double-click `ChromaForever.exe` to run — **no installer, runtime, or external dependencies required** (uses the .NET Framework 4.x built into Windows 10/11).

### Option 2: Build from Source

Chroma Forever has **zero third-party dependencies** and compiles in ~1 second using the C# compiler (`csc.exe`) already included with Windows.

```powershell
git clone https://github.com/BlackwellArchitecture/Chroma-Forever.git
cd Chroma-Forever
.\build.bat
```

Or compile manually in PowerShell / Command Prompt:

```bat
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /unsafe /optimize+ /target:winexe /out:ChromaForever.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll Program.cs GifEngine.cs
```

---

## Usage

### GUI Controls & Shortcuts

| Action | Shortcut / Control |
| :--- | :--- |
| Load image or GIF | Drag & drop onto window, or click **Open Image / GIF** |
| Paste screenshot from clipboard | `Ctrl+V` or **Paste (Ctrl+V)** |
| Compare original vs keyed | Hold **Hold: Compare** |
| Undo / Redo manual edits | `Ctrl+Z` / `Ctrl+Y` |
| Detect seamless GIF loop | Click **Detect Loop** (toggle **1x Cycle** for single-cycle detection) |
| Auto-crop empty canvas | Check **Remove extra space (auto-crop canvas)** |

### Command-Line Usage

Open a file directly in the GUI:

```powershell
.\ChromaForever.exe "path\to\animation.gif"
```

Run headless decode, loop detection, auto-crop, and export benchmark:

```powershell
.\ChromaForever.exe --bench "path\to\input.gif" "path\to\output.gif"
```

---

## Project Structure

- [`Program.cs`](Program.cs) — Native WinForms UI, real-time preview canvas, manual tools, playback scrubber, and export pipeline.
- [`GifEngine.cs`](GifEngine.cs) — Unsafe native GIF87a/GIF89a decoder, chroma keyer + spill suppression, multi-threaded loop detector, union bounding-box cropper, and parallel LZW GIF encoder.
- [`build.bat`](build.bat) — Zero-dependency build script using Windows' built-in .NET Framework 4.x `csc.exe`.

---

## License

Released under the [MIT License](LICENSE).
