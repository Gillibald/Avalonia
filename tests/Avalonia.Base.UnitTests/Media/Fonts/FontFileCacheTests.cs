using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Media.Fonts
{
    public class FontFileCacheTests : IDisposable
    {
        private static readonly OpenTypeTag s_testTag = new('t', 'e', 's', 't');

        private readonly string _directory = Directory.CreateTempSubdirectory("avalonia-fonts-").FullName;

        private readonly IDisposable _app = StartApplication();

        public void Dispose()
        {
            _app.Dispose();

            Directory.Delete(_directory, true);
        }

        [Fact]
        public void Applications_Should_Not_Share_Font_Data()
        {
            var path = WriteFont("application.ttf", 1);

            Assert.True(SfntFace.TryLoad(path, 0, out var face));

            using (face)
            {
                using (StartApplication())
                {
                    Assert.Equal(0, CountEntries("application.ttf"));
                }

                Assert.Equal(1, CountEntries("application.ttf"));
            }
        }

        [Fact]
        public void A_File_Should_Load_Without_A_Font_Manager()
        {
            var path = WriteFont("private.ttf", 4);

            using (AvaloniaLocator.EnterScope())
            {
                AvaloniaLocator.CurrentMutable.Bind<FontManager>().ToConstant<FontManager>(null!);

                Assert.True(SfntFace.TryLoad(path, 0, out var face));

                Assert.Equal(4, face.ReadTestTable());
                Assert.Empty(FontFileCache.GetSnapshot());

                face.Dispose();
            }
        }

        [Fact]
        public void Faces_Of_One_File_Should_Share_Its_Data_Until_The_Last_Is_Disposed()
        {
            var path = WriteFont("shared.ttf", 1);

            Assert.True(SfntFace.TryLoad(path, 0, out var first));
            Assert.True(SfntFace.TryLoad(path, 0, out var second));

            Assert.Equal(1, CountEntries("shared.ttf"));

            first.Dispose();

            Assert.Equal(1, second.ReadTestTable());
            Assert.Equal(1, CountEntries("shared.ttf"));

            second.Dispose();

            Assert.Equal(0, CountEntries("shared.ttf"));
        }

        [Fact]
        public unsafe void Pinned_Data_Should_Outlive_The_Last_Face()
        {
            var path = WriteFont("pinned.ttf", 7);

            Assert.True(SfntFace.TryLoad(path, 0, out var face));
            Assert.True(face.TryGetFontFileData(out var data, out _));

            var handle = data.Pin();

            face.Dispose();

            Assert.Equal(7, ((byte*)handle.Pointer)[data.Length - 1]);
            Assert.Equal(7, data.Span[data.Length - 1]);
            Assert.Equal(1, CountEntries("pinned.ttf"));

            handle.Dispose();

            Assert.Equal(0, CountEntries("pinned.ttf"));
        }

        [Fact]
        public unsafe void Pinned_Table_Should_Outlive_A_Face_Loaded_From_A_Stream()
        {
            Assert.True(SfntFace.TryLoad(new MemoryStream(BuildFont(9)), out var face));
            Assert.True(face.TryGetTable(s_testTag, out var table));

            var handle = table.Pin();

            face.Dispose();

            Assert.Equal(9, ((byte*)handle.Pointer)[0]);
            Assert.Equal(9, table.Span[0]);

            handle.Dispose();
        }

        [Fact]
        public void A_File_Should_Be_Mapped()
        {
            Assert.True(SfntFace.TryLoad(WriteFont("mapped.ttf", 3), 0, out var face));

            using (face)
            {
                Assert.Equal(typeof(FontFileMemory), FontFileCache.GetSnapshot()
                    .Single(x => x.Key is string key && key.EndsWith("mapped.ttf")).OwnerType);
                Assert.Equal(3, face.ReadTestTable());
            }
        }

        [Fact]
        public void A_Loaded_File_Should_Be_Replaceable()
        {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows does not replace a mapped file.");

            var path = WriteFont("replaced.ttf", 1);
            var update = WriteFont("update.ttf", 2);

            Assert.True(SfntFace.TryLoad(path, 0, out var face));

            using (face)
            {
                File.Move(update, path, overwrite: true);

                Assert.Equal(1, face.ReadTestTable());
            }

            Assert.True(SfntFace.TryLoad(path, 0, out var updated));

            using (updated)
            {
                Assert.Equal(2, updated.ReadTestTable());
            }
        }

        [Fact]
        public void A_File_Another_Handle_Writes_To_Should_Load()
        {
            var path = WriteFont("writer.ttf", 1);

            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

            Assert.True(SfntFace.TryLoad(path, 0, out var face));

            using (face)
            {
                Assert.Equal(1, face.ReadTestTable());
            }
        }

        [Fact]
        public void A_Link_Should_Be_Resolved_Again_After_It_Changes()
        {
            var link = Path.Combine(_directory, "link.ttf");
            var oldTarget = WriteFont("old.ttf", 1);

            CreateLink(link, oldTarget);

            Assert.True(SfntFace.TryLoad(link, 0, out var face));
            Assert.Equal(1, face.ReadTestTable());

            face.Dispose();

            File.Delete(link);
            File.Delete(oldTarget);
            CreateLink(link, WriteFont("new.ttf", 2));

            Assert.True(SfntFace.TryLoad(link, 0, out face));

            using (face)
            {
                Assert.Equal(2, face.ReadTestTable());
            }
        }

        [Fact]
        public void A_File_Under_A_Linked_Directory_Should_Share_Its_Data()
        {
            var directory = Path.Combine(_directory, "fonts");

            Directory.CreateDirectory(Path.Combine(directory, "sub"));

            var path = WriteFont(Path.Combine("fonts", "sub", "linked.ttf"), 1);
            var link = Path.Combine(_directory, "linked");

            CreateLink(link, directory);

            Assert.True(SfntFace.TryLoad(path, 0, out var first));
            Assert.True(SfntFace.TryLoad(Path.Combine(link, "sub", "linked.ttf"), 0, out var second));

            using (first)
            using (second)
            {
                Assert.Equal(1, CountEntries("linked.ttf"));
            }
        }

        private static IDisposable StartApplication()
        {
            var app = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                systemFontProvider: new TestFontManager()));

            _ = FontManager.Current;

            return app;
        }

        private static int CountEntries(string fileName) =>
            FontFileCache.GetSnapshot().Count(x => x.Key is string path && Path.GetFileName(path) == fileName);

        private static void CreateLink(string link, string target)
        {
            try
            {
                if (Directory.Exists(target))
                {
                    Directory.CreateSymbolicLink(link, target);
                }
                else
                {
                    File.CreateSymbolicLink(link, target);
                }
            }
            catch (IOException) when (OperatingSystem.IsWindows())
            {
                Assert.Skip("Creating links needs a privilege this user does not have.");
            }
        }

        private string WriteFont(string name, byte value)
        {
            var path = Path.Combine(_directory, name);

            File.WriteAllBytes(path, BuildFont(value));

            return path;
        }

        /// <summary>
        /// Builds a font file with a single table that holds the value.
        /// </summary>
        private static byte[] BuildFont(byte value)
        {
            var font = new byte[12 + 16 + 1];

            BinaryPrimitives.WriteUInt32BigEndian(font, 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(12), s_testTag);
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(20), 28);
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(24), 1);

            font[28] = value;

            return font;
        }
    }

    internal static class SfntFaceTestExtensions
    {
        public static byte ReadTestTable(this SfntFace face)
        {
            Assert.True(face.TryGetTable(new OpenTypeTag('t', 'e', 's', 't'), out var table));

            return table.Span[0];
        }
    }
}
