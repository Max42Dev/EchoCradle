using System;
using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    public sealed class MenuSkinTests
    {
        /// <summary>A plain frame: solid rails, free middle.</summary>
        private static byte[] Png(int width, int height, int rail, byte middleAlpha = 0, byte railAlpha = 255)
        {
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            try
            {
                var pixels = new Color32[width * height];
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        bool middle = x >= rail && x < width - rail && y >= rail && y < height - rail;
                        pixels[y * width + x] = new Color32(200, 120, 60, middle ? middleAlpha : railAlpha);
                    }
                texture.SetPixels32(pixels);
                return texture.EncodeToPNG();
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        [Test]
        public void Frame_GivesADarkGroundInItsOwnColour()
        {
            using MenuFrame frame = MenuFrame.Panel(Png(480, 480, 60));
            Assert.That(frame.Ground.maxColorComponent, Is.LessThan(0.2f), "white text must be readable");
            Assert.That(frame.Ground.r, Is.GreaterThan(frame.Ground.b), "keeps the hue of the frame");
            Assert.That(frame.Ground.a, Is.InRange(0.5f, 0.99f));
        }

        [Test]
        public void PicturesThatAreNoFrames_AreRefused()
        {
            Assert.Throws<ArgumentException>(() => MenuFrame.Panel(Png(480, 480, 60, middleAlpha: 255)), "covered text area");
            Assert.Throws<ArgumentException>(() => MenuFrame.Panel(Png(480, 480, 60, railAlpha: 0)), "empty");
            Assert.Throws<ArgumentException>(() => MenuFrame.Panel(Png(128, 128, 16)), "wrong size");
            Assert.Throws<ArgumentException>(() => new MenuSkin(Png(480, 480, 60), Png(480, 480, 60)), "a panel is no button");
            Assert.DoesNotThrow(() => new MenuSkin(Png(480, 480, 60), Png(496, 176, 42)).Dispose());
        }

        [TestCase(50f, 100f, 1)]
        [TestCase(100f, 100f, 1)]
        [TestCase(300f, 100f, 3)]
        [TestCase(520f, 100f, 5)]
        [TestCase(0f, 100f, 1)]
        public void Edges_RepeatAnOddNumberOfTimes(float length, float picture, int expected) =>
            Assert.That(MenuFrame.Repeats(length, picture), Is.EqualTo(expected));

        [Test]
        public void SmallBoxes_KeepBothCorners()
        {
            using MenuFrame frame = MenuFrame.Panel(Png(480, 480, 60));
            var small = new Rect(0f, 0f, 300f, 30f);
            Assert.That(frame.Scale(small, 0.22f) * 2f * 100f, Is.LessThan(30.001f));
            Assert.That(frame.Scale(new Rect(0f, 0f, 300f, 300f), 0.22f), Is.EqualTo(0.22f));
            Assert.That(frame.Inside(small, 0.1f).height, Is.EqualTo(18f).Within(0.001f));
        }
    }
}
