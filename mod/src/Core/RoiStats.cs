using System;
using System.Collections.Generic;

namespace DevBridge.Core
{
    public sealed class RoiResult
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int PixelCount;
        public float MeanR;
        public float MeanG;
        public float MeanB;
        public byte MinR;
        public byte MinG;
        public byte MinB;
        public byte MaxR;
        public byte MaxG;
        public byte MaxB;
        public float PctBlack;
        public float PctNearBlack;
        public float PctClipped;

        public Dictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object>
            {
                ["x"] = X,
                ["y"] = Y,
                ["width"] = Width,
                ["height"] = Height,
                ["pixels"] = PixelCount,
                ["mean"] = new[] { MeanR, MeanG, MeanB },
                ["min"] = new[] { (int)MinR, (int)MinG, (int)MinB },
                ["max"] = new[] { (int)MaxR, (int)MaxG, (int)MaxB },
                ["pctBlack"] = PctBlack,
                ["pctNearBlack"] = PctNearBlack,
                ["pctClipped"] = PctClipped
            };
        }
    }

    /// <summary>
    /// Computes RGB summary statistics over a region of interest in a raw RGB24 or RGBA32 byte buffer.
    /// Origin (0,0) is top-left when topDown is true, or bottom-left (Unity Texture2D layout) when false.
    /// </summary>
    public static class RoiStats
    {
        public static RoiResult Compute(
            byte[] pixels,
            int texWidth,
            int texHeight,
            int bytesPerPixel,
            int roiX,
            int roiY,
            int roiW,
            int roiH,
            bool topDown = false,
            int nearBlackThreshold = 5,
            int clippedThreshold = 254)
        {
            if (pixels == null || texWidth <= 0 || texHeight <= 0 || (bytesPerPixel != 3 && bytesPerPixel != 4))
            {
                throw new ArgumentException("Invalid pixel buffer or format.");
            }
            if (pixels.Length < texWidth * texHeight * bytesPerPixel)
            {
                throw new ArgumentException("Pixel buffer is smaller than width * height * bytesPerPixel.");
            }

            if (roiW <= 0) roiW = texWidth;
            if (roiH <= 0) roiH = texHeight;
            int x0 = Math.Max(0, Math.Min(roiX, texWidth - 1));
            int y0 = Math.Max(0, Math.Min(roiY, texHeight - 1));
            int x1 = Math.Max(x0 + 1, Math.Min(x0 + roiW, texWidth));
            int y1 = Math.Max(y0 + 1, Math.Min(y0 + roiH, texHeight));

            double sumR = 0.0, sumG = 0.0, sumB = 0.0;
            byte minR = 255, minG = 255, minB = 255;
            byte maxR = 0, maxG = 0, maxB = 0;
            long blackCount = 0;
            long nearBlackCount = 0;
            long clippedCount = 0;
            long total = 0;

            int stride = texWidth * bytesPerPixel;
            for (int y = y0; y < y1; y++)
            {
                int rowIndex = topDown ? y : (texHeight - 1 - y);
                int rowOffset = rowIndex * stride;
                for (int x = x0; x < x1; x++)
                {
                    int idx = rowOffset + x * bytesPerPixel;
                    byte r = pixels[idx];
                    byte g = pixels[idx + 1];
                    byte b = pixels[idx + 2];

                    sumR += r;
                    sumG += g;
                    sumB += b;
                    if (r < minR) minR = r;
                    if (g < minG) minG = g;
                    if (b < minB) minB = b;
                    if (r > maxR) maxR = r;
                    if (g > maxG) maxG = g;
                    if (b > maxB) maxB = b;

                    if (r == 0 && g == 0 && b == 0) blackCount++;
                    if (r < nearBlackThreshold && g < nearBlackThreshold && b < nearBlackThreshold) nearBlackCount++;
                    if (r >= clippedThreshold || g >= clippedThreshold || b >= clippedThreshold) clippedCount++;
                    total++;
                }
            }

            return new RoiResult
            {
                X = x0,
                Y = y0,
                Width = x1 - x0,
                Height = y1 - y0,
                PixelCount = (int)total,
                MeanR = total > 0 ? (float)(sumR / total) : 0f,
                MeanG = total > 0 ? (float)(sumG / total) : 0f,
                MeanB = total > 0 ? (float)(sumB / total) : 0f,
                MinR = total > 0 ? minR : (byte)0,
                MinG = total > 0 ? minG : (byte)0,
                MinB = total > 0 ? minB : (byte)0,
                MaxR = total > 0 ? maxR : (byte)0,
                MaxG = total > 0 ? maxG : (byte)0,
                MaxB = total > 0 ? maxB : (byte)0,
                PctBlack = total > 0 ? (float)(100.0 * blackCount / total) : 0f,
                PctNearBlack = total > 0 ? (float)(100.0 * nearBlackCount / total) : 0f,
                PctClipped = total > 0 ? (float)(100.0 * clippedCount / total) : 0f
            };
        }
    }
}
