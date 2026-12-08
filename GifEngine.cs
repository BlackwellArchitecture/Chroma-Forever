using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ChromaForever
{
    public struct ChromaParams
    {
        public bool AutoEnabled;
        public byte KeyR, KeyG, KeyB;
        public int Intensity;   // 0..100
        public int Smoothness;  // 0..100
        public int Despill;     // 0..100
        public int Choke;       // 0..4
    }

    public struct GifEncodeOptions
    {
        public int MaxColors;    // 16..255
        public double Scale;     // 0.2..1.0
        public int FrameStep;    // 1 or 2
        public int LossyFuzz;    // 0..24
        public bool Dither;
        public int AlphaCutoff;  // 128
        public bool TrimSpace;   // Remove extra empty canvas space around touched area
        public System.Drawing.Rectangle CropRect; // Computed union bbox (if TrimSpace)
    }

    public class GifFrame
    {
        public int Width;
        public int Height;
        public int DelayMs;
        public byte[] Bgra; // Native Windows 32bpp BGRA for zero-copy GDI+ blitting!
    }

    public class DecodedGif
    {
        public int Width;
        public int Height;
        public List<GifFrame> Frames = new List<GifFrame>();
    }

    public struct LoopCandidate
    {
        public int Start;
        public int End;
        public int Length;
        public double SeamErr;
        public int Confidence;
        public double Score;
    }

    public class ManualOp
    {
        public string Type; // "wand", "color", "erase", "restore"
        public int X, Y;
        public byte R, G, B;
        public int Tolerance;
        public int Softness;
        public int BrushSize;
        public List<System.Drawing.Point> Points;
    }

    public static unsafe class GifEngine
    {
        // =====================================================================
        // FAST UNSAFE GIF87a / GIF89a DECODER (outputs native BGRA frames)
        // =====================================================================
        public static DecodedGif DecodeGif(byte[] data)
        {
            int pos = 0;
            int len = data.Length;
            if (len < 13) throw new InvalidDataException("File too small to be a GIF.");

            bool is87 = data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8' && data[4] == '7' && data[5] == 'a';
            bool is89 = data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8' && data[4] == '9' && data[5] == 'a';
            if (!is87 && !is89) throw new InvalidDataException("Invalid GIF header.");
            pos = 6;

            int width = data[pos] | (data[pos + 1] << 8); pos += 2;
            int height = data[pos] | (data[pos + 1] << 8); pos += 2;
            byte packed = data[pos++];
            pos += 2; // bgColorIndex, aspect

            bool hasGct = (packed & 0x80) != 0;
            int gctSize = 1 << ((packed & 0x07) + 1);
            byte[] gct = null;
            if (hasGct)
            {
                gct = new byte[gctSize * 3];
                Buffer.BlockCopy(data, pos, gct, 0, gct.Length);
                pos += gct.Length;
            }

            var result = new DecodedGif { Width = width, Height = height };
            int frameBytes = width * height * 4;
            byte[] canvas = new byte[frameBytes];
            byte[] prevCanvas = null;

            int delayMs = 100;
            int disposal = 0;
            bool hasTrans = false;
            int transIdx = -1;

            // Reusable LZW buffers (zero per-frame GC!)
            int[] prefix = new int[4096];
            byte[] suffix = new byte[4096];
            byte[] stack = new byte[4096];
            byte[] pixelBuf = new byte[width * height];
            byte[] lzwBuf = new byte[65536];

            while (pos < len)
            {
                byte blockId = data[pos++];
                if (blockId == 0x3B) break; // Trailer
                else if (blockId == 0x21)
                {
                    if (pos >= len) break;
                    byte extLabel = data[pos++];
                    if (extLabel == 0xF9)
                    {
                        byte bSize = data[pos++];
                        byte gcePacked = data[pos++];
                        int delayCs = data[pos] | (data[pos + 1] << 8); pos += 2;
                        transIdx = data[pos++];
                        pos++; // terminator
                        if (bSize > 4) pos += (bSize - 4);
                        delayMs = delayCs > 0 ? delayCs * 10 : 100;
                        disposal = (gcePacked >> 2) & 0x07;
                        hasTrans = (gcePacked & 0x01) != 0;
                    }
                    else
                    {
                        while (pos < len)
                        {
                            int s = data[pos++];
                            if (s == 0) break;
                            pos += s;
                        }
                    }
                }
                else if (blockId == 0x2C)
                {
                    int left = data[pos] | (data[pos + 1] << 8); pos += 2;
                    int top = data[pos] | (data[pos + 1] << 8); pos += 2;
                    int imgW = data[pos] | (data[pos + 1] << 8); pos += 2;
                    int imgH = data[pos] | (data[pos + 1] << 8); pos += 2;
                    byte imgPacked = data[pos++];

                    bool hasLct = (imgPacked & 0x80) != 0;
                    bool interlaced = (imgPacked & 0x40) != 0;
                    int lctSize = 1 << ((imgPacked & 0x07) + 1);
                    byte[] colorTable = gct;
                    if (hasLct)
                    {
                        colorTable = new byte[lctSize * 3];
                        Buffer.BlockCopy(data, pos, colorTable, 0, colorTable.Length);
                        pos += colorTable.Length;
                    }

                    int minCodeSize = data[pos++];
                    // Read sub-blocks into reusable lzwBuf
                    int lzwLen = 0;
                    while (pos < len)
                    {
                        int s = data[pos++];
                        if (s == 0) break;
                        if (lzwLen + s > lzwBuf.Length)
                        {
                            Array.Resize(ref lzwBuf, Math.Max(lzwBuf.Length * 2, lzwLen + s));
                        }
                        Buffer.BlockCopy(data, pos, lzwBuf, lzwLen, s);
                        pos += s;
                        lzwLen += s;
                    }

                    int pixelCount = imgW * imgH;
                    if (pixelBuf.Length < pixelCount) pixelBuf = new byte[pixelCount];
                    LzwDecode(minCodeSize, lzwBuf, lzwLen, pixelBuf, pixelCount, prefix, suffix, stack);

                    if (disposal == 3)
                    {
                        if (prevCanvas == null) prevCanvas = new byte[frameBytes];
                        Buffer.BlockCopy(canvas, 0, prevCanvas, 0, frameBytes);
                    }

                    if (colorTable != null)
                    {
                        fixed (byte* pCanvas = canvas, pCt = colorTable, pPix = pixelBuf)
                        {
                            if (!interlaced)
                            {
                                for (int y = 0; y < imgH; y++)
                                {
                                    int dstY = top + y;
                                    if ((uint)dstY >= (uint)height) continue;
                                    byte* srcRow = pPix + y * imgW;
                                    byte* dstRow = pCanvas + (dstY * width + left) * 4;
                                    for (int x = 0; x < imgW; x++)
                                    {
                                        int dstX = left + x;
                                        if ((uint)dstX >= (uint)width) continue;
                                        int ci = srcRow[x];
                                        if (hasTrans && ci == transIdx) continue;
                                        byte* c = pCt + ci * 3;
                                        byte* d = dstRow + x * 4;
                                        d[0] = c[2]; // B
                                        d[1] = c[1]; // G
                                        d[2] = c[0]; // R
                                        d[3] = 255;  // A
                                    }
                                }
                            }
                            else
                            {
                                int[] starts = { 0, 4, 2, 1 };
                                int[] steps = { 8, 8, 4, 2 };
                                int srcY = 0;
                                for (int p = 0; p < 4; p++)
                                {
                                    for (int y = starts[p]; y < imgH; y += steps[p])
                                    {
                                        int dstY = top + y;
                                        byte* srcRow = pPix + srcY * imgW;
                                        srcY++;
                                        if ((uint)dstY >= (uint)height) continue;
                                        byte* dstRow = pCanvas + (dstY * width + left) * 4;
                                        for (int x = 0; x < imgW; x++)
                                        {
                                            int dstX = left + x;
                                            if ((uint)dstX >= (uint)width) continue;
                                            int ci = srcRow[x];
                                            if (hasTrans && ci == transIdx) continue;
                                            byte* c = pCt + ci * 3;
                                            byte* d = dstRow + x * 4;
                                            d[0] = c[2];
                                            d[1] = c[1];
                                            d[2] = c[0];
                                            d[3] = 255;
                                        }
                                    }
                                }
                            }
                        }
                    }

                    byte[] snapshot = new byte[frameBytes];
                    Buffer.BlockCopy(canvas, 0, snapshot, 0, frameBytes);
                    result.Frames.Add(new GifFrame
                    {
                        Width = width,
                        Height = height,
                        DelayMs = delayMs,
                        Bgra = snapshot
                    });

                    if (disposal == 2)
                    {
                        fixed (byte* pCanvas = canvas)
                        {
                            for (int y = 0; y < imgH; y++)
                            {
                                int dstY = top + y;
                                if ((uint)dstY >= (uint)height) continue;
                                int startX = Math.Max(0, left);
                                int endX = Math.Min(width, left + imgW);
                                uint* dst = (uint*)(pCanvas + (dstY * width + startX) * 4);
                                for (int x = startX; x < endX; x++) *dst++ = 0;
                            }
                        }
                    }
                    else if (disposal == 3 && prevCanvas != null)
                    {
                        Buffer.BlockCopy(prevCanvas, 0, canvas, 0, frameBytes);
                    }

                    delayMs = 100;
                    disposal = 0;
                    hasTrans = false;
                    transIdx = -1;
                }
            }

            if (result.Frames.Count == 0) throw new InvalidDataException("No frames found in GIF.");
            return result;
        }

        private static void LzwDecode(int minCodeSize, byte[] data, int dataLen, byte[] outBuf, int pixelCount, int[] prefix, byte[] suffix, byte[] stack)
        {
            int clearCode = 1 << minCodeSize;
            int eoiCode = clearCode + 1;
            int codeSize = minCodeSize + 1;
            int codeMask = (1 << codeSize) - 1;
            int nextCode = eoiCode + 1;

            for (int i = 0; i < clearCode; i++)
            {
                prefix[i] = -1;
                suffix[i] = (byte)i;
            }

            fixed (byte* pData = data, pOut = outBuf, pSuffix = suffix, pStack = stack)
            fixed (int* pPrefix = prefix)
            {
                int outPos = 0, bitBuf = 0, bitCount = 0, dataPos = 0, prevCode = -1;
                byte firstChar = 0;

                while (outPos < pixelCount)
                {
                    while (bitCount < codeSize)
                    {
                        if (dataPos >= dataLen) return;
                        bitBuf |= pData[dataPos++] << bitCount;
                        bitCount += 8;
                    }

                    int code = bitBuf & codeMask;
                    bitBuf >>= codeSize;
                    bitCount -= codeSize;

                    if (code == clearCode)
                    {
                        codeSize = minCodeSize + 1;
                        codeMask = (1 << codeSize) - 1;
                        nextCode = eoiCode + 1;
                        prevCode = -1;
                        continue;
                    }
                    if (code == eoiCode) break;

                    int inCode = code;
                    int stackPos = 0;
                    if (code >= nextCode)
                    {
                        if (prevCode == -1) break;
                        pStack[stackPos++] = firstChar;
                        inCode = prevCode;
                    }
                    while (inCode >= clearCode)
                    {
                        pStack[stackPos++] = pSuffix[inCode];
                        inCode = pPrefix[inCode];
                        if (stackPos >= 4096) break;
                    }

                    firstChar = pSuffix[inCode];
                    pStack[stackPos++] = firstChar;

                    while (stackPos > 0 && outPos < pixelCount)
                    {
                        pOut[outPos++] = pStack[--stackPos];
                    }

                    if (prevCode != -1 && nextCode < 4096)
                    {
                        pPrefix[nextCode] = prevCode;
                        pSuffix[nextCode] = firstChar;
                        nextCode++;
                        if (nextCode > codeMask && codeSize < 12)
                        {
                            codeSize++;
                            codeMask = (1 << codeSize) - 1;
                        }
                    }
                    prevCode = code;
                }
            }
        }

        // =====================================================================
        // FAST UNSAFE CHROMA KEY + MANUAL OPS (BGRA in -> BGRA out)
        // =====================================================================
        public static void ProcessFrame(byte[] srcBgra, byte[] dstBgra, int width, int height, ChromaParams cp, List<ManualOp> manualOps)
        {
            int total = width * height;
            if (cp.AutoEnabled && cp.Intensity > 0)
            {
                float kR = cp.KeyR, kG = cp.KeyG, kB = cp.KeyB;
                float kY = 0.299f * kR + 0.587f * kG + 0.114f * kB;
                float kCb = -0.168736f * kR - 0.331264f * kG + 0.5f * kB + 128f;
                float kCr = 0.5f * kR - 0.418688f * kG - 0.081312f * kB + 128f;

                int domMode = 1;
                if (cp.KeyG >= cp.KeyR && cp.KeyG >= cp.KeyB) domMode = 1;
                else if (cp.KeyB >= cp.KeyR && cp.KeyB >= cp.KeyG) domMode = 2;
                else if (cp.KeyR > 160 && cp.KeyB > 160 && cp.KeyG < 100) domMode = 3;
                else domMode = 0;

                float thresh = cp.Intensity * 1.35f;
                float smooth = Math.Max(1f, cp.Smoothness * 0.75f);
                float invSmooth = 1f / smooth;
                float threshSq = thresh * thresh;
                float outer = thresh + smooth;
                float outerSq = outer * outer;
                float despillAmt = cp.Despill * 0.01f;

                fixed (byte* pSrc = srcBgra, pDst = dstBgra)
                {
                    byte* s = pSrc;
                    byte* d = pDst;
                    for (int i = 0; i < total; i++, s += 4, d += 4)
                    {
                        byte a = s[3];
                        if (a == 0)
                        {
                            *(uint*)d = 0;
                            continue;
                        }
                        int b = s[0], g = s[1], r = s[2];
                        float y = 0.299f * r + 0.587f * g + 0.114f * b;
                        float cb = -0.168736f * r - 0.331264f * g + 0.5f * b + 128f;
                        float cr = 0.5f * r - 0.418688f * g - 0.081312f * b + 128f;
                        float dCb = cb - kCb;
                        float dCr = cr - kCr;
                        float dL = (y - kY) * 0.22f;
                        float distSq = dCb * dCb + dCr * dCr + dL * dL;

                        int newA = a;
                        if (distSq <= threshSq)
                        {
                            newA = 0;
                        }
                        else if (distSq < outerSq)
                        {
                            float dist = (float)Math.Sqrt(distSq);
                            newA = (int)(a * ((dist - thresh) * invSmooth) + 0.5f);
                        }

                        if (newA > 0 && despillAmt > 0f)
                        {
                            if (domMode == 1)
                            {
                                int lim = r > b ? r : b;
                                if (g > lim) g = (int)(g - (g - lim) * despillAmt + 0.5f);
                            }
                            else if (domMode == 2)
                            {
                                int lim = r > g ? r : g;
                                if (b > lim) b = (int)(b - (b - lim) * despillAmt + 0.5f);
                            }
                            else if (domMode == 3)
                            {
                                int lim = g;
                                if (r > lim && b > lim)
                                {
                                    int spill = (r < b ? r : b) - lim;
                                    r = (int)(r - spill * despillAmt + 0.5f);
                                    b = (int)(b - spill * despillAmt + 0.5f);
                                }
                            }
                            else
                            {
                                int lim = g > b ? g : b;
                                if (r > lim) r = (int)(r - (r - lim) * despillAmt + 0.5f);
                            }
                        }

                        d[0] = (byte)b;
                        d[1] = (byte)g;
                        d[2] = (byte)r;
                        d[3] = (byte)newA;
                    }
                }

                if (cp.Choke > 0)
                {
                    int rad = cp.Choke;
                    byte[] tempA = new byte[total];
                    fixed (byte* pDst = dstBgra, pTmp = tempA)
                    {
                        for (int y = 0; y < height; y++)
                        {
                            int row = y * width;
                            for (int x = 0; x < width; x++)
                            {
                                byte minA = 255;
                                int x0 = x - rad; if (x0 < 0) x0 = 0;
                                int x1 = x + rad; if (x1 >= width) x1 = width - 1;
                                for (int kx = x0; kx <= x1; kx++)
                                {
                                    byte av = pDst[(row + kx) * 4 + 3];
                                    if (av < minA) { minA = av; if (minA == 0) break; }
                                }
                                pTmp[row + x] = minA;
                            }
                        }
                        for (int y = 0; y < height; y++)
                        {
                            int y0 = y - rad; if (y0 < 0) y0 = 0;
                            int y1 = y + rad; if (y1 >= height) y1 = height - 1;
                            for (int x = 0; x < width; x++)
                            {
                                byte minA = 255;
                                for (int ky = y0; ky <= y1; ky++)
                                {
                                    byte av = pTmp[ky * width + x];
                                    if (av < minA) { minA = av; if (minA == 0) break; }
                                }
                                pDst[(y * width + x) * 4 + 3] = minA;
                            }
                        }
                    }
                }
            }
            else
            {
                Buffer.BlockCopy(srcBgra, 0, dstBgra, 0, total * 4);
            }

            if (manualOps != null && manualOps.Count > 0)
            {
                ApplyManualOps(srcBgra, dstBgra, width, height, manualOps);
            }
        }

        private static void ApplyManualOps(byte[] srcBgra, byte[] dstBgra, int width, int height, List<ManualOp> ops)
        {
            int total = width * height;
            byte[] maskType = new byte[total];
            byte[] maskAlpha = new byte[total];

            for (int o = 0; o < ops.Count; o++)
            {
                var op = ops[o];
                if (op.Type == "wand")
                {
                    int sx = Math.Max(0, Math.Min(width - 1, op.X));
                    int sy = Math.Max(0, Math.Min(height - 1, op.Y));
                    int startIdx = sy * width + sx;
                    float tol = op.Tolerance * 2.55f;
                    float soft = op.Softness * 2.2f;
                    float hardSq = tol * tol;
                    float softLim = tol + soft;
                    float softSq = softLim * softLim;

                    byte[] visited = new byte[total];
                    int[] queue = new int[total];
                    int head = 0, tail = 0;
                    visited[startIdx] = 1;
                    queue[tail++] = startIdx;

                    fixed (byte* pSrc = srcBgra, pMt = maskType, pMa = maskAlpha, pVis = visited)
                    fixed (int* pQ = queue)
                    {
                        while (head < tail)
                        {
                            int idx = pQ[head++];
                            int off = idx * 4;
                            int db = pSrc[off] - op.B;
                            int dg = pSrc[off + 1] - op.G;
                            int dr = pSrc[off + 2] - op.R;
                            int dSq = dr * dr + dg * dg + db * db;
                            if (dSq <= hardSq)
                            {
                                pMt[idx] = 1;
                                pMa[idx] = 0;
                            }
                            else if (soft > 0 && dSq < softSq)
                            {
                                byte a = (byte)((Math.Sqrt(dSq) - tol) / soft * 255.0 + 0.5);
                                if (pMt[idx] != 1 || a < pMa[idx]) { pMt[idx] = 1; pMa[idx] = a; }
                                continue;
                            }
                            else continue;

                            int x = idx % width;
                            int y = idx / width;
                            if (x > 0 && pVis[idx - 1] == 0) { pVis[idx - 1] = 1; pQ[tail++] = idx - 1; }
                            if (x + 1 < width && pVis[idx + 1] == 0) { pVis[idx + 1] = 1; pQ[tail++] = idx + 1; }
                            if (y > 0 && pVis[idx - width] == 0) { pVis[idx - width] = 1; pQ[tail++] = idx - width; }
                            if (y + 1 < height && pVis[idx + width] == 0) { pVis[idx + width] = 1; pQ[tail++] = idx + width; }
                        }
                    }
                }
                else if (op.Type == "color")
                {
                    float tol = op.Tolerance * 2.55f;
                    float soft = op.Softness * 2.2f;
                    float hardSq = tol * tol;
                    float softLim = tol + soft;
                    float softSq = softLim * softLim;
                    fixed (byte* pSrc = srcBgra, pMt = maskType, pMa = maskAlpha)
                    {
                        for (int idx = 0; idx < total; idx++)
                        {
                            int off = idx * 4;
                            int db = pSrc[off] - op.B;
                            int dg = pSrc[off + 1] - op.G;
                            int dr = pSrc[off + 2] - op.R;
                            int dSq = dr * dr + dg * dg + db * db;
                            if (dSq <= hardSq) { pMt[idx] = 1; pMa[idx] = 0; }
                            else if (soft > 0 && dSq < softSq)
                            {
                                byte a = (byte)((Math.Sqrt(dSq) - tol) / soft * 255.0 + 0.5);
                                if (pMt[idx] != 1 || a < pMa[idx]) { pMt[idx] = 1; pMa[idx] = a; }
                            }
                        }
                    }
                }
                else if ((op.Type == "erase" || op.Type == "restore") && op.Points != null)
                {
                    bool isRestore = op.Type == "restore";
                    float rad = Math.Max(1f, op.BrushSize * 0.5f);
                    float rSq = rad * rad;
                    fixed (byte* pMt = maskType, pMa = maskAlpha)
                    {
                        for (int i = 0; i < op.Points.Count; i++)
                        {
                            var p1 = op.Points[i];
                            StampBrush(p1.X, p1.Y, rad, rSq, isRestore, width, height, pMt, pMa);
                            if (i > 0)
                            {
                                var p0 = op.Points[i - 1];
                                double dist = Math.Sqrt((p1.X - p0.X) * (p1.X - p0.X) + (p1.Y - p0.Y) * (p1.Y - p0.Y));
                                double step = Math.Max(1.0, rad * 0.35);
                                if (dist > step)
                                {
                                    int steps = (int)Math.Ceiling(dist / step);
                                    for (int s = 1; s < steps; s++)
                                    {
                                        double t = (double)s / steps;
                                        StampBrush(p0.X + (p1.X - p0.X) * t, p0.Y + (p1.Y - p0.Y) * t, rad, rSq, isRestore, width, height, pMt, pMa);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            fixed (byte* pSrc = srcBgra, pDst = dstBgra, pMt = maskType, pMa = maskAlpha)
            {
                for (int idx = 0; idx < total; idx++)
                {
                    byte m = pMt[idx];
                    if (m == 0) continue;
                    int off = idx * 4;
                    if (m == 1)
                    {
                        if (pMa[idx] < pDst[off + 3]) pDst[off + 3] = pMa[idx];
                    }
                    else if (m == 2)
                    {
                        *(uint*)(pDst + off) = *(uint*)(pSrc + off);
                    }
                }
            }
        }

        private static void StampBrush(double cx, double cy, float rad, float rSq, bool isRestore, int width, int height, byte* pMt, byte* pMa)
        {
            int minX = Math.Max(0, (int)Math.Floor(cx - rad));
            int maxX = Math.Min(width - 1, (int)Math.Ceiling(cx + rad));
            int minY = Math.Max(0, (int)Math.Floor(cy - rad));
            int maxY = Math.Min(height - 1, (int)Math.Ceiling(cy + rad));
            for (int y = minY; y <= maxY; y++)
            {
                double dy = y - cy;
                double dySq = dy * dy;
                int row = y * width;
                for (int x = minX; x <= maxX; x++)
                {
                    double dx = x - cx;
                    if (dx * dx + dySq <= rSq)
                    {
                        int idx = row + x;
                        pMt[idx] = isRestore ? (byte)2 : (byte)1;
                        pMa[idx] = isRestore ? (byte)255 : (byte)0;
                    }
                }
            }
        }

        // =====================================================================
        // MULTI-THREADED FAST LOOP DETECTOR (Downsample-first + Harmonic 1x Cycle)
        // =====================================================================
        public static List<LoopCandidate> DetectLoops(DecodedGif gif, ChromaParams cp, List<ManualOp> manualOps, out double avgStepDiff, bool preferSingleCycle = true)
        {
            int n = gif.Frames.Count;
            avgStepDiff = 0;
            if (n < 6) return new List<LoopCandidate>();

            // Fast 24x24 premultiplied RGBA fingerprint (2304 bytes/frame — fits L1/L2 cache!)
            const int fpW = 24, fpH = 24;
            const int fpLen = fpW * fpH * 4;
            byte[][] fingerprints = new byte[n][];

            float kR = cp.KeyR, kG = cp.KeyG, kB = cp.KeyB;
            float kY = 0.299f * kR + 0.587f * kG + 0.114f * kB;
            float kCb = -0.168736f * kR - 0.331264f * kG + 0.5f * kB + 128f;
            float kCr = 0.5f * kR - 0.418688f * kG - 0.081312f * kB + 128f;
            float thresh = cp.Intensity * 1.35f;
            float smooth = Math.Max(1f, cp.Smoothness * 0.75f);
            float threshSq = thresh * thresh;
            float outerSq = (thresh + smooth) * (thresh + smooth);

            int srcW = gif.Width, srcH = gif.Height;
            int[] sampleX = new int[fpW];
            int[] sampleY = new int[fpH];
            for (int x = 0; x < fpW; x++) sampleX[x] = Math.Min(srcW - 1, (int)((x + 0.5) * srcW / fpW));
            for (int y = 0; y < fpH; y++) sampleY[y] = Math.Min(srcH - 1, (int)((y + 0.5) * srcH / fpH));

            // 1. Parallel fingerprint extraction across all CPU cores
            Parallel.For(0, n, i =>
            {
                byte[] src = gif.Frames[i].Bgra;
                byte[] fp = new byte[fpLen];
                fixed (byte* pSrc = src, pFp = fp)
                {
                    int p = 0;
                    for (int y = 0; y < fpH; y++)
                    {
                        int rowOff = sampleY[y] * srcW;
                        for (int x = 0; x < fpW; x++)
                        {
                            int off = (rowOff + sampleX[x]) * 4;
                            byte b = pSrc[off], g = pSrc[off + 1], r = pSrc[off + 2], a = pSrc[off + 3];
                            if (cp.AutoEnabled && cp.Intensity > 0 && a > 0)
                            {
                                float yy = 0.299f * r + 0.587f * g + 0.114f * b;
                                float cb = -0.168736f * r - 0.331264f * g + 0.5f * b + 128f;
                                float cr = 0.5f * r - 0.418688f * g - 0.081312f * b + 128f;
                                float dCb = cb - kCb, dCr = cr - kCr, dL = (yy - kY) * 0.22f;
                                float distSq = dCb * dCb + dCr * dCr + dL * dL;
                                if (distSq <= threshSq) a = 0;
                                else if (distSq < outerSq) a = (byte)(a * ((Math.Sqrt(distSq) - thresh) / smooth));
                            }
                            if (a == 0)
                            {
                                pFp[p++] = 0; pFp[p++] = 0; pFp[p++] = 0; pFp[p++] = 0;
                            }
                            else
                            {
                                pFp[p++] = (byte)((r * a) >> 8);
                                pFp[p++] = (byte)((g * a) >> 8);
                                pFp[p++] = (byte)((b * a) >> 8);
                                pFp[p++] = a;
                            }
                        }
                    }
                }
                fingerprints[i] = fp;
            });

            // 2. Step diffs & motion prefix sums
            double[] stepDiffs = new double[n - 1];
            double totalStep = 0;
            for (int i = 0; i < n - 1; i++)
            {
                double d = FpDiff(fingerprints[i], fingerprints[i + 1]);
                stepDiffs[i] = d;
                totalStep += d;
            }
            avgStepDiff = totalStep / Math.Max(1, n - 1);
            if (avgStepDiff < 0.05) return new List<LoopCandidate>();

            double[] stepPrefix = new double[n];
            for (int i = 0; i < n - 1; i++) stepPrefix[i + 1] = stepPrefix[i] + stepDiffs[i];

            int minLen = n > 60 ? 12 : Math.Max(4, (int)(n * 0.22));
            double avgStepLocal = avgStepDiff;

            // 3. Parallel pairwise diff matrix
            float[] diffMat = new float[n * n];
            Parallel.For(0, n, i =>
            {
                byte[] fpI = fingerprints[i];
                int row = i * n;
                for (int j = i + 1; j < n; j++)
                {
                    float d = (float)FpDiff(fpI, fingerprints[j]);
                    diffMat[row + j] = d;
                    diffMat[j * n + i] = d;
                }
            });

            // 4. Parallel search for best seam per start frame
            var perStartBest = new List<LoopCandidate>[n];
            Parallel.For(0, n - minLen, start =>
            {
                var localBest = new List<LoopCandidate>(4);
                double worstKept = double.MaxValue;

                for (int end = start + minLen - 1; end < n - 1; end++)
                {
                    int len = end - start + 1;
                    double innerMotion = (stepPrefix[end] - stepPrefix[start]) / Math.Max(1, len - 1);
                    if (innerMotion < avgStepLocal * 0.35) continue;

                    int nextIdx = end + 1;
                    double errSum = diffMat[start * n + nextIdx];
                    double wSum = 1.0;

                    if (nextIdx + 1 < n && start + 1 <= end)
                    {
                        errSum += diffMat[(start + 1) * n + (nextIdx + 1)] * 0.7;
                        wSum += 0.7;
                    }
                    if (start > 0)
                    {
                        errSum += diffMat[(start - 1) * n + end] * 0.7;
                        wSum += 0.7;
                    }
                    if (nextIdx + 2 < n && start + 2 <= end)
                    {
                        errSum += diffMat[(start + 2) * n + (nextIdx + 2)] * 0.35;
                        wSum += 0.35;
                    }

                    double seamErr = errSum / wSum;
                    double score = seamErr + start * 0.0001 + len * 0.00015;
                    if (localBest.Count < 3 || score < worstKept)
                    {
                        double ratio = seamErr / Math.Max(avgStepLocal, 0.5);
                        int conf = (int)Math.Round(Math.Max(0, Math.Min(100, 100.0 * Math.Exp(-0.55 * ratio))));
                        localBest.Add(new LoopCandidate
                        {
                            Start = start,
                            End = end,
                            Length = len,
                            SeamErr = seamErr,
                            Confidence = conf,
                            Score = score
                        });
                        if (localBest.Count > 6)
                        {
                            localBest.Sort((a, b) => a.Score.CompareTo(b.Score));
                            localBest.RemoveRange(3, localBest.Count - 3);
                            worstKept = localBest[localBest.Count - 1].Score;
                        }
                    }
                }
                perStartBest[start] = localBest;
            });

            var all = new List<LoopCandidate>();
            for (int i = 0; i < n - minLen; i++)
            {
                if (perStartBest[i] != null) all.AddRange(perStartBest[i]);
            }
            all.Sort((a, b) => a.Score.CompareTo(b.Score));

            var top = new List<LoopCandidate>();
            for (int i = 0; i < all.Count && top.Count < 6; i++)
            {
                var c = all[i];
                bool close = false;
                for (int t = 0; t < top.Count; t++)
                {
                    if (Math.Abs(top[t].Length - c.Length) <= 2 && Math.Abs(top[t].Start - c.Start) <= 3)
                    {
                        close = true;
                        break;
                    }
                }
                if (!close) top.Add(c);
            }

            // 5. Harmonic 1x Single-Cycle Promotion:
            // If best loop is a 2x/3x/4x multiple of a shorter high-confidence cycle, promote the 1x cycle to #1!
            if (preferSingleCycle && top.Count > 1)
            {
                var best = top[0];
                int bestSingleIdx = -1;
                int shortestLen = best.Length;
                for (int i = 1; i < top.Count; i++)
                {
                    var c = top[i];
                    if (c.Length >= shortestLen) continue;
                    double mult = (double)best.Length / c.Length;
                    double nearestInt = Math.Round(mult);
                    if (nearestInt >= 2.0 && Math.Abs(mult - nearestInt) <= 0.08 &&
                        c.SeamErr <= best.SeamErr * 1.25 && c.Confidence >= 65)
                    {
                        shortestLen = c.Length;
                        bestSingleIdx = i;
                    }
                }
                if (bestSingleIdx > 0)
                {
                    var single = top[bestSingleIdx];
                    top.RemoveAt(bestSingleIdx);
                    top.Insert(0, single);
                }
            }

            if (top.Count > 4) top.RemoveRange(4, top.Count - 4);
            return top;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double FpDiff(byte[] a, byte[] b)
        {
            int sum = 0;
            int len = a.Length;
            fixed (byte* pa = a, pb = b)
            {
                int i = 0;
                int limit = len - 3;
                for (; i < limit; i += 4)
                {
                    int d0 = pa[i] - pb[i];
                    int d1 = pa[i + 1] - pb[i + 1];
                    int d2 = pa[i + 2] - pb[i + 2];
                    int d3 = pa[i + 3] - pb[i + 3];
                    sum += (d0 < 0 ? -d0 : d0) + (d1 < 0 ? -d1 : d1) + (d2 < 0 ? -d2 : d2) + (d3 < 0 ? -d3 : d3);
                }
                for (; i < len; i++)
                {
                    int d = pa[i] - pb[i];
                    sum += d < 0 ? -d : d;
                }
            }
            return (double)sum / len;
        }

        // =====================================================================
        // MULTI-THREADED GIF89a ENCODER (Tight BBox Crop + Box Downscale + Parallel LZW!)
        // =====================================================================
        private class EncodedFrameChunk
        {
            public int Left, Top, Width, Height;
            public int DelayCs;
            public byte ColorTableBits;
            public byte MinCodeSize;
            public byte[] ColorTable;
            public byte[] LzwData;
        }

        // =====================================================================
        // PARALLEL UNION BOUNDING BOX ("Remove Extra Space" across all frames)
        // =====================================================================
        public static System.Drawing.Rectangle ComputeFrameBounds(byte[] bgra, int width, int height, int alphaCutoff = 16, int pad = 2)
        {
            int minX = width, minY = height, maxX = -1, maxY = -1;
            fixed (byte* p = bgra)
            {
                for (int y = 0; y < height; y++)
                {
                    byte* row = p + y * width * 4;
                    for (int x = 0; x < width; x++)
                    {
                        if (row[x * 4 + 3] >= alphaCutoff)
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
            }
            if (maxX < minX || maxY < minY) return new System.Drawing.Rectangle(0, 0, width, height);
            minX = Math.Max(0, minX - pad);
            minY = Math.Max(0, minY - pad);
            maxX = Math.Min(width - 1, maxX + pad);
            maxY = Math.Min(height - 1, maxY + pad);
            return new System.Drawing.Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        public static System.Drawing.Rectangle ComputeGifUnionBounds(
            DecodedGif gif, int loopStart, int loopEnd, ChromaParams cp, List<ManualOp> manualOps, int alphaCutoff = 16, int pad = 2)
        {
            if (gif == null || gif.Frames.Count == 0) return System.Drawing.Rectangle.Empty;
            int w = gif.Width, h = gif.Height;
            int count = loopEnd - loopStart + 1;
            if (count <= 0) return new System.Drawing.Rectangle(0, 0, w, h);

            int[] fMinX = new int[count];
            int[] fMinY = new int[count];
            int[] fMaxX = new int[count];
            int[] fMaxY = new int[count];

            Parallel.For(0, count, i =>
            {
                int srcIdx = loopStart + i;
                byte[] keyed = new byte[w * h * 4];
                ProcessFrame(gif.Frames[srcIdx].Bgra, keyed, w, h, cp, manualOps);
                int lx = w, ly = h, rx = -1, ry = -1;
                fixed (byte* p = keyed)
                {
                    for (int y = 0; y < h; y++)
                    {
                        byte* row = p + y * w * 4;
                        for (int x = 0; x < w; x++)
                        {
                            if (row[x * 4 + 3] >= alphaCutoff)
                            {
                                if (x < lx) lx = x;
                                if (x > rx) rx = x;
                                if (y < ly) ly = y;
                                if (y > ry) ry = y;
                            }
                        }
                    }
                }
                fMinX[i] = lx; fMinY[i] = ly; fMaxX[i] = rx; fMaxY[i] = ry;
            });

            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int i = 0; i < count; i++)
            {
                if (fMaxX[i] < fMinX[i]) continue;
                if (fMinX[i] < minX) minX = fMinX[i];
                if (fMinY[i] < minY) minY = fMinY[i];
                if (fMaxX[i] > maxX) maxX = fMaxX[i];
                if (fMaxY[i] > maxY) maxY = fMaxY[i];
            }

            if (maxX < minX || maxY < minY) return new System.Drawing.Rectangle(0, 0, w, h);
            minX = Math.Max(0, minX - pad);
            minY = Math.Max(0, minY - pad);
            maxX = Math.Min(w - 1, maxX + pad);
            maxY = Math.Min(h - 1, maxY + pad);
            return new System.Drawing.Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        public static byte[] CropBgra(byte[] src, int sw, int sh, System.Drawing.Rectangle crop)
        {
            if (crop.X == 0 && crop.Y == 0 && crop.Width == sw && crop.Height == sh) return src;
            byte[] dst = new byte[crop.Width * crop.Height * 4];
            int rowBytes = crop.Width * 4;
            for (int y = 0; y < crop.Height; y++)
            {
                Buffer.BlockCopy(src, ((crop.Y + y) * sw + crop.X) * 4, dst, y * rowBytes, rowBytes);
            }
            return dst;
        }

        public static long EstimateGifSizeBytes(
            DecodedGif gif,
            int loopStart,
            int loopEnd,
            ChromaParams cp,
            List<ManualOp> manualOps,
            GifEncodeOptions opts)
        {
            if (gif == null || gif.Frames.Count == 0) return 0;
            int srcW = gif.Width, srcH = gif.Height;
            var crop = (opts.TrimSpace && opts.CropRect.Width > 0 && opts.CropRect.Height > 0)
                ? opts.CropRect
                : new System.Drawing.Rectangle(0, 0, srcW, srcH);

            int outW = Math.Max(1, (int)Math.Round(crop.Width * opts.Scale));
            int outH = Math.Max(1, (int)Math.Round(crop.Height * opts.Scale));
            int step = Math.Max(1, opts.FrameStep);

            int totalOut = ((loopEnd - loopStart) / step) + 1;
            if (totalOut <= 0) return 0;

            // Sample up to 6 evenly spaced frames in parallel (~10-15ms!) for accurate real-world byte estimate
            int sampleCount = Math.Min(6, totalOut);
            long[] sampleBytes = new long[sampleCount];

            Parallel.For(0, sampleCount, s =>
            {
                int fOffset = sampleCount == 1 ? 0 : (int)Math.Round((double)s * (totalOut - 1) / (sampleCount - 1));
                int srcIdx = Math.Min(loopEnd, loopStart + fOffset * step);
                byte[] keyed = new byte[srcW * srcH * 4];
                ProcessFrame(gif.Frames[srcIdx].Bgra, keyed, srcW, srcH, cp, manualOps);
                byte[] cropped = CropBgra(keyed, srcW, srcH, crop);
                byte[] finalBgra = (outW != crop.Width || outH != crop.Height) ? ResizeBgraBox(cropped, crop.Width, crop.Height, outW, outH) : cropped;
                var chunk = QuantizeAndLzwEncodeCropped(finalBgra, outW, outH, 3, opts);
                // 8 (GCE) + 10 (ImageDesc) + ColorTable + 1 (minCodeSize) + LzwData
                sampleBytes[s] = 19 + chunk.ColorTable.Length + chunk.LzwData.Length;
            });

            long sum = 0;
            for (int i = 0; i < sampleCount; i++) sum += sampleBytes[i];
            double avgPerFrame = (double)sum / sampleCount;
            return (long)(33 + avgPerFrame * totalOut);
        }

        public static byte[] EncodeGifParallel(
            DecodedGif gif,
            int loopStart,
            int loopEnd,
            ChromaParams cp,
            List<ManualOp> manualOps,
            GifEncodeOptions opts,
            Action<int, int> onProgress)
        {
            int srcW = gif.Width, srcH = gif.Height;
            var crop = (opts.TrimSpace && opts.CropRect.Width > 0 && opts.CropRect.Height > 0)
                ? opts.CropRect
                : new System.Drawing.Rectangle(0, 0, srcW, srcH);

            int outW = Math.Max(1, (int)Math.Round(crop.Width * opts.Scale));
            int outH = Math.Max(1, (int)Math.Round(crop.Height * opts.Scale));
            int step = Math.Max(1, opts.FrameStep);

            var indicesToEncode = new List<int>();
            var delaysCs = new List<int>();
            for (int i = loopStart; i <= loopEnd; i += step)
            {
                int delaySum = gif.Frames[i].DelayMs;
                for (int k = 1; k < step && i + k <= loopEnd; k++)
                {
                    delaySum += gif.Frames[i + k].DelayMs;
                }
                indicesToEncode.Add(i);
                delaysCs.Add(Math.Max(2, (int)Math.Round(delaySum / 10.0)));
            }

            int totalOut = indicesToEncode.Count;
            var chunks = new EncodedFrameChunk[totalOut];
            int completed = 0;

            // Process, union-crop, downscale, tight-crop, quantize, and LZW-encode every frame in parallel across all CPU cores!
            Parallel.For(0, totalOut, fIdx =>
            {
                int srcIdx = indicesToEncode[fIdx];
                byte[] keyed = new byte[srcW * srcH * 4];
                ProcessFrame(gif.Frames[srcIdx].Bgra, keyed, srcW, srcH, cp, manualOps);

                byte[] cropped = CropBgra(keyed, srcW, srcH, crop);
                byte[] finalBgra = (outW != crop.Width || outH != crop.Height)
                    ? ResizeBgraBox(cropped, crop.Width, crop.Height, outW, outH)
                    : cropped;

                var chunk = QuantizeAndLzwEncodeCropped(finalBgra, outW, outH, delaysCs[fIdx], opts);
                chunks[fIdx] = chunk;

                int done = Interlocked.Increment(ref completed);
                if (onProgress != null) onProgress(done, totalOut);
            });

            // Assemble GIF89a byte stream sequentially (pure memory copies, < 2ms)
            using (var ms = new MemoryStream(totalOut * 4096))
            {
                // Header
                ms.Write(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, 0, 6);
                // Logical Screen Descriptor
                ms.Write(new byte[] {
                    (byte)(outW & 0xFF), (byte)(outW >> 8),
                    (byte)(outH & 0xFF), (byte)(outH >> 8),
                    0x70, 0x00, 0x00
                }, 0, 7);

                // NETSCAPE2.0 infinite loop
                if (totalOut > 1)
                {
                    ms.Write(new byte[] {
                        0x21, 0xFF, 0x0B,
                        0x4E, 0x45, 0x54, 0x53, 0x43, 0x41, 0x50, 0x45, 0x32, 0x2E, 0x30,
                        0x03, 0x01, 0x00, 0x00, 0x00
                    }, 0, 19);
                }

                for (int i = 0; i < totalOut; i++)
                {
                    var c = chunks[i];
                    // Graphic Control Extension (disposal=2, transparency index=0)
                    ms.Write(new byte[] {
                        0x21, 0xF9, 0x04,
                        0x09,
                        (byte)(c.DelayCs & 0xFF), (byte)(c.DelayCs >> 8),
                        0x00, 0x00
                    }, 0, 8);

                    // Image Descriptor using tight non-transparent bounding box!
                    ms.Write(new byte[] {
                        0x2C,
                        (byte)(c.Left & 0xFF), (byte)(c.Left >> 8),
                        (byte)(c.Top & 0xFF), (byte)(c.Top >> 8),
                        (byte)(c.Width & 0xFF), (byte)(c.Width >> 8),
                        (byte)(c.Height & 0xFF), (byte)(c.Height >> 8),
                        (byte)(0x80 | c.ColorTableBits)
                    }, 0, 10);

                    ms.Write(c.ColorTable, 0, c.ColorTable.Length);
                    ms.WriteByte(c.MinCodeSize);
                    ms.Write(c.LzwData, 0, c.LzwData.Length);
                }

                ms.WriteByte(0x3B); // Trailer
                return ms.ToArray();
            }
        }

        // High-quality area-averaged box downscaler (premultiplied alpha so green/transparent borders never bleed!)
        public static byte[] ResizeBgraBox(byte[] src, int sw, int sh, int dw, int dh)
        {
            byte[] dst = new byte[dw * dh * 4];
            double scaleX = (double)sw / dw;
            double scaleY = (double)sh / dh;

            fixed (byte* pSrc = src, pDst = dst)
            {
                for (int y = 0; y < dh; y++)
                {
                    int sy0 = (int)(y * scaleY);
                    int sy1 = Math.Min(sh, Math.Max(sy0 + 1, (int)Math.Ceiling((y + 1) * scaleY)));
                    int dRow = y * dw;
                    for (int x = 0; x < dw; x++)
                    {
                        int sx0 = (int)(x * scaleX);
                        int sx1 = Math.Min(sw, Math.Max(sx0 + 1, (int)Math.Ceiling((x + 1) * scaleX)));

                        long sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                        int count = 0;
                        for (int sy = sy0; sy < sy1; sy++)
                        {
                            byte* sRow = pSrc + sy * sw * 4;
                            for (int sx = sx0; sx < sx1; sx++)
                            {
                                byte* sp = sRow + sx * 4;
                                int a = sp[3];
                                sumB += sp[0] * a;
                                sumG += sp[1] * a;
                                sumR += sp[2] * a;
                                sumA += a;
                                count++;
                            }
                        }

                        byte* dp = pDst + (dRow + x) * 4;
                        if (sumA == 0 || count == 0)
                        {
                            *(uint*)dp = 0;
                        }
                        else
                        {
                            dp[0] = (byte)(sumB / sumA);
                            dp[1] = (byte)(sumG / sumA);
                            dp[2] = (byte)(sumR / sumA);
                            dp[3] = (byte)(sumA / count);
                        }
                    }
                }
            }
            return dst;
        }

        // Computes tight opaque bounding box so we skip quantizing/LZW-encoding 60-75% empty transparent space!
        private static EncodedFrameChunk QuantizeAndLzwEncodeCropped(byte[] fullBgra, int fullW, int fullH, int delayCs, GifEncodeOptions opts)
        {
            int cutoff = opts.AlphaCutoff;
            int minX = fullW, minY = fullH, maxX = -1, maxY = -1;

            fixed (byte* p = fullBgra)
            {
                for (int y = 0; y < fullH; y++)
                {
                    byte* row = p + y * fullW * 4;
                    for (int x = 0; x < fullW; x++)
                    {
                        if (row[x * 4 + 3] >= cutoff)
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
            }

            if (maxX < minX || maxY < minY)
            {
                // Entire frame is transparent — emit 1x1 transparent frame
                byte[] empty1 = new byte[4];
                var emptyChunk = QuantizeAndLzwEncode(empty1, 1, 1, delayCs, opts);
                emptyChunk.Left = 0; emptyChunk.Top = 0; emptyChunk.Width = 1; emptyChunk.Height = 1;
                return emptyChunk;
            }

            int cropW = maxX - minX + 1;
            int cropH = maxY - minY + 1;
            byte[] cropped;
            if (cropW == fullW && cropH == fullH)
            {
                cropped = fullBgra;
            }
            else
            {
                cropped = new byte[cropW * cropH * 4];
                int rowBytes = cropW * 4;
                for (int y = 0; y < cropH; y++)
                {
                    Buffer.BlockCopy(fullBgra, ((minY + y) * fullW + minX) * 4, cropped, y * rowBytes, rowBytes);
                }
            }

            var chunk = QuantizeAndLzwEncode(cropped, cropW, cropH, delayCs, opts);
            chunk.Left = minX;
            chunk.Top = minY;
            chunk.Width = cropW;
            chunk.Height = cropH;
            return chunk;
        }

        private static EncodedFrameChunk QuantizeAndLzwEncode(byte[] bgra, int w, int h, int delayCs, GifEncodeOptions opts)
        {
            int pixelCount = w * h;
            int maxOpaque = Math.Max(2, Math.Min(255, opts.MaxColors));
            int alphaCutoff = opts.AlphaCutoff;

            // Exact-palette fast path or Median-Cut
            var unique = new Dictionary<int, int>(260);
            bool exactMode = true;

            fixed (byte* p = bgra)
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    int off = i * 4;
                    if (p[off + 3] < alphaCutoff) continue;
                    int key = (p[off + 2] << 16) | (p[off + 1] << 8) | p[off];
                    if (!unique.ContainsKey(key))
                    {
                        unique[key] = unique.Count + 1;
                        if (unique.Count > maxOpaque) { exactMode = false; break; }
                    }
                }
            }

            byte[] palR = new byte[256];
            byte[] palG = new byte[256];
            byte[] palB = new byte[256];
            int palLen = 1; // index 0 = transparent

            if (exactMode && unique.Count > 0)
            {
                foreach (var kv in unique)
                {
                    int idx = kv.Value;
                    palR[idx] = (byte)((kv.Key >> 16) & 0xFF);
                    palG[idx] = (byte)((kv.Key >> 8) & 0xFF);
                    palB[idx] = (byte)(kv.Key & 0xFF);
                }
                palLen = unique.Count + 1;
            }
            else
            {
                // Ultra-fast 15-bit weighted RGB histogram Median-Cut (10x faster than per-pixel sorting!)
                int[] hist = new int[32768];
                int totalOpaque = 0;
                fixed (byte* p = bgra, pHist = new byte[1])
                {
                    for (int i = 0; i < pixelCount; i++)
                    {
                        int off = i * 4;
                        if (p[off + 3] < alphaCutoff) continue;
                        int key = ((p[off + 2] >> 3) << 10) | ((p[off + 1] >> 3) << 5) | (p[off] >> 3);
                        hist[key]++;
                        totalOpaque++;
                    }
                }

                if (totalOpaque == 0)
                {
                    palLen = 2;
                }
                else
                {
                    // Collect non-zero 15-bit color buckets
                    var bins = new List<int>(1024);
                    for (int k = 0; k < 32768; k++)
                    {
                        if (hist[k] > 0) bins.Add(k);
                    }

                    int[] allBins = bins.ToArray();
                    // Each box is (startIdx, count) inside allBins — zero sub-array allocations!
                    var boxStarts = new int[maxOpaque];
                    var boxCounts = new int[maxOpaque];
                    int boxCount = 1;
                    boxStarts[0] = 0;
                    boxCounts[0] = allBins.Length;

                    while (boxCount < maxOpaque)
                    {
                        int bestIdx = -1;
                        double bestScore = -1;
                        int bestShift = 10;

                        for (int b = 0; b < boxCount; b++)
                        {
                            int cnt = boxCounts[b];
                            if (cnt < 2) continue;
                            int st = boxStarts[b];
                            int minR = 31, maxR = 0, minG = 31, maxG = 0, minB = 31, maxB = 0;
                            long pop = 0;
                            for (int k = st; k < st + cnt; k++)
                            {
                                int c = allBins[k];
                                pop += hist[c];
                                int r = (c >> 10) & 31, g = (c >> 5) & 31, bl = c & 31;
                                if (r < minR) minR = r; if (r > maxR) maxR = r;
                                if (g < minG) minG = g; if (g > maxG) maxG = g;
                                if (bl < minB) minB = bl; if (bl > maxB) maxB = bl;
                            }
                            int rR = maxR - minR, gR = maxG - minG, bR = maxB - minB;
                            int maxRange = Math.Max(rR, Math.Max(gR, bR));
                            if (maxRange == 0) continue;
                            double score = maxRange * Math.Sqrt(pop);
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestIdx = b;
                                bestShift = (rR >= gR && rR >= bR) ? 10 : (gR >= bR ? 5 : 0);
                            }
                        }
                        if (bestIdx == -1) break;

                        int s0 = boxStarts[bestIdx];
                        int c0 = boxCounts[bestIdx];
                        int sh = bestShift;
                        // Fast 32-bucket counting sort (O(n) instead of O(n log n)!)
                        int[] bCount = new int[32];
                        for (int k = s0; k < s0 + c0; k++) bCount[(allBins[k] >> sh) & 31]++;
                        int[] bOff = new int[32];
                        int acc = 0;
                        for (int v = 0; v < 32; v++) { bOff[v] = acc; acc += bCount[v]; }
                        int[] tmp = new int[c0];
                        for (int k = s0; k < s0 + c0; k++)
                        {
                            int bin = allBins[k];
                            tmp[bOff[(bin >> sh) & 31]++] = bin;
                        }
                        Array.Copy(tmp, 0, allBins, s0, c0);

                        // Split at weighted population median
                        long totalPop = 0;
                        for (int k = s0; k < s0 + c0; k++) totalPop += hist[allBins[k]];
                        long halfPop = totalPop >> 1;
                        long runPop = 0;
                        int mid = 1;
                        for (int k = 0; k < c0 - 1; k++)
                        {
                            runPop += hist[allBins[s0 + k]];
                            mid = k + 1;
                            if (runPop >= halfPop) break;
                        }

                        boxCounts[bestIdx] = mid;
                        boxStarts[boxCount] = s0 + mid;
                        boxCounts[boxCount] = c0 - mid;
                        boxCount++;
                    }

                    for (int b = 0; b < boxCount; b++)
                    {
                        int st = boxStarts[b];
                        int cnt = boxCounts[b];
                        long sr = 0, sg = 0, sb = 0, wSum = 0;
                        for (int k = st; k < st + cnt; k++)
                        {
                            int c = allBins[k];
                            long wgt = hist[c];
                            sr += (((c >> 10) & 31) * 255 / 31) * wgt;
                            sg += (((c >> 5) & 31) * 255 / 31) * wgt;
                            sb += ((c & 31) * 255 / 31) * wgt;
                            wSum += wgt;
                        }
                        if (wSum > 0)
                        {
                            palR[palLen] = (byte)((sr + wSum / 2) / wSum);
                            palG[palLen] = (byte)((sg + wSum / 2) / wSum);
                            palB[palLen] = (byte)((sb + wSum / 2) / wSum);
                        }
                        palLen++;
                    }
                }
            }

            int tablePow = 2;
            while ((1 << tablePow) < palLen && tablePow < 8) tablePow++;
            int tableSize = 1 << tablePow;
            byte[] colorTable = new byte[tableSize * 3];
            for (int i = 0; i < palLen; i++)
            {
                colorTable[i * 3] = palR[i];
                colorTable[i * 3 + 1] = palG[i];
                colorTable[i * 3 + 2] = palB[i];
            }

            // Map pixels to palette indices using 5-bit cache
            byte[] cache = new byte[32768];
            for (int i = 0; i < 32768; i++) cache[i] = 255;

            byte[] indices = new byte[pixelCount];
            int fuzzSq = opts.LossyFuzz > 0 ? opts.LossyFuzz * opts.LossyFuzz * 9 : 0;
            double ditherAmp = opts.Dither ? (maxOpaque <= 32 ? 2.4 : maxOpaque <= 64 ? 1.8 : 1.1) : 0.0;
            double[] bayer4 = {
                -7.5, 0.5, -5.5, 2.5,
                4.5, -3.5, 6.5, -1.5,
                -4.5, 3.5, -6.5, 1.5,
                7.5, -0.5, 5.5, -2.5
            };

            fixed (byte* pBgra = bgra, pIdx = indices, pCache = cache, pR = palR, pG = palG, pB = palB)
            {
                byte prevIdx = 0;
                int prevR = 0, prevG = 0, prevB = 0;

                for (int i = 0; i < pixelCount; i++)
                {
                    int off = i * 4;
                    if (pBgra[off + 3] < alphaCutoff)
                    {
                        pIdx[i] = 0;
                        prevIdx = 0;
                        continue;
                    }
                    int b = pBgra[off], g = pBgra[off + 1], r = pBgra[off + 2];

                    if (fuzzSq > 0 && prevIdx != 0)
                    {
                        int dr = r - prevR, dg = g - prevG, db = b - prevB;
                        if (dr * dr * 2 + dg * dg * 4 + db * db * 3 <= fuzzSq)
                        {
                            pIdx[i] = prevIdx;
                            continue;
                        }
                    }

                    if (exactMode && fuzzSq == 0)
                    {
                        int exactIdx;
                        if (unique.TryGetValue((r << 16) | (g << 8) | b, out exactIdx))
                        {
                            pIdx[i] = (byte)exactIdx;
                            prevIdx = (byte)exactIdx;
                            prevR = r; prevG = g; prevB = b;
                            continue;
                        }
                    }

                    if (ditherAmp > 0)
                    {
                        int bv = (int)Math.Round(bayer4[i & 15] * ditherAmp);
                        r = Math.Max(0, Math.Min(255, r + bv));
                        g = Math.Max(0, Math.Min(255, g + bv));
                        b = Math.Max(0, Math.Min(255, b + bv));
                    }

                    int cKey = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
                    byte best = pCache[cKey];
                    if (best == 255)
                    {
                        int bestDist = int.MaxValue;
                        best = 1;
                        for (int k = 1; k < palLen; k++)
                        {
                            int dr = r - pR[k], dg = g - pG[k], db = b - pB[k];
                            int dist = dr * dr * 2 + dg * dg * 4 + db * db * 3;
                            if (dist < bestDist)
                            {
                                bestDist = dist;
                                best = (byte)k;
                                if (dist == 0) break;
                            }
                        }
                        pCache[cKey] = best;
                    }
                    pIdx[i] = best;
                    prevIdx = best;
                    prevR = pR[best]; prevG = pG[best]; prevB = pB[best];
                }
            }

            byte minCodeSize = (byte)Math.Max(2, tablePow);
            byte[] lzwData = LzwEncode(indices, minCodeSize);

            return new EncodedFrameChunk
            {
                DelayCs = delayCs,
                ColorTableBits = (byte)(tablePow - 1),
                MinCodeSize = minCodeSize,
                ColorTable = colorTable,
                LzwData = lzwData
            };
        }

        private static byte[] LzwEncode(byte[] indices, int minCodeSize)
        {
            int clearCode = 1 << minCodeSize;
            int eoiCode = clearCode + 1;
            int codeSize = minCodeSize + 1;
            int nextCode = eoiCode + 1;

            const int TABLE_SIZE = 8192;
            const int TABLE_MASK = TABLE_SIZE - 1;
            int[] keys = new int[TABLE_SIZE];
            short[] vals = new short[TABLE_SIZE];
            for (int i = 0; i < TABLE_SIZE; i++) keys[i] = -1;

            var outMs = new MemoryStream(indices.Length / 2 + 64);
            byte[] sub = new byte[256];
            int subPos = 0;
            int bitBuf = 0, bitCount = 0;

            Action flushSub = () =>
            {
                if (subPos > 0)
                {
                    outMs.WriteByte((byte)subPos);
                    outMs.Write(sub, 0, subPos);
                    subPos = 0;
                }
            };

            Action<int> writeCode = code =>
            {
                bitBuf |= code << bitCount;
                bitCount += codeSize;
                while (bitCount >= 8)
                {
                    sub[subPos++] = (byte)(bitBuf & 0xFF);
                    bitBuf >>= 8;
                    bitCount -= 8;
                    if (subPos == 255) flushSub();
                }
            };

            writeCode(clearCode);

            if (indices.Length > 0)
            {
                fixed (byte* pIdx = indices)
                fixed (int* pKeys = keys)
                fixed (short* pVals = vals)
                {
                    int prefix = pIdx[0];
                    int len = indices.Length;
                    for (int i = 1; i < len; i++)
                    {
                        byte k = pIdx[i];
                        int key = (prefix << 8) | k;
                        int h = (int)(((uint)(key * 2654435761u)) >> 19) & TABLE_MASK;
                        int found = -1;
                        while (pKeys[h] != -1)
                        {
                            if (pKeys[h] == key) { found = pVals[h]; break; }
                            h = (h + 1) & TABLE_MASK;
                        }
                        if (found != -1)
                        {
                            prefix = found;
                        }
                        else
                        {
                            writeCode(prefix);
                            if (nextCode < 4096)
                            {
                                pKeys[h] = key;
                                pVals[h] = (short)nextCode++;
                                if (nextCode > (1 << codeSize) && codeSize < 12) codeSize++;
                            }
                            else
                            {
                                writeCode(clearCode);
                                for (int t = 0; t < TABLE_SIZE; t++) pKeys[t] = -1;
                                codeSize = minCodeSize + 1;
                                nextCode = eoiCode + 1;
                            }
                            prefix = k;
                        }
                    }
                    writeCode(prefix);
                }
            }

            writeCode(eoiCode);
            if (bitCount > 0)
            {
                sub[subPos++] = (byte)(bitBuf & 0xFF);
                if (subPos == 255) flushSub();
            }
            flushSub();
            outMs.WriteByte(0); // block terminator
            return outMs.ToArray();
        }
    }
}
