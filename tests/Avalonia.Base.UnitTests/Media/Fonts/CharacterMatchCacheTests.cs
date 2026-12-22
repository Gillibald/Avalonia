#nullable enable

using Avalonia.Media;
using Avalonia.Media.Fonts;
using Xunit;

namespace Avalonia.Base.UnitTests.Media.Fonts
{
    public class CharacterMatchCacheTests
    {
        private static readonly FontFamily s_family = new("Family");

        [Fact]
        public void Should_Not_Exceed_Its_Capacity()
        {
            var cache = new CharacterMatchCache(100);

            for (var i = 0; i < 1000; i++)
            {
                cache.Add(CreateKey(i), new CharacterMatchCache.Match(s_family, null));

                Assert.True(cache.Count <= 100);
            }

            Assert.True(cache.TryGet(CreateKey(999), out _));
            Assert.False(cache.TryGet(CreateKey(0), out _));
        }

        [Fact]
        public void Should_Keep_Entries_In_Use()
        {
            var cache = new CharacterMatchCache(100);

            cache.Add(CreateKey(-1), new CharacterMatchCache.Match(s_family, null));

            for (var i = 0; i < 1000; i++)
            {
                cache.Add(CreateKey(i), default);

                Assert.True(cache.TryGet(CreateKey(-1), out var match));
                Assert.Same(s_family, match.FontFamily);
            }
        }

        [Fact]
        public void Should_Tell_Requests_Apart()
        {
            var cache = new CharacterMatchCache();
            var key = CreateKey('A');

            cache.Add(key, new CharacterMatchCache.Match(s_family, null));

            Assert.True(cache.TryGet(CreateKey('A'), out _));
            Assert.False(cache.TryGet(key with { CultureName = "ja-JP" }, out _));
            Assert.False(cache.TryGet(key with { FamilyName = "Family" }, out _));
            Assert.False(cache.TryGet(key with
            {
                Properties = new FontCollectionKey(FontStyle.Normal, FontWeight.Bold, FontStretch.Normal)
            }, out _));
        }

        private static CharacterMatchCache.Key CreateKey(int codepoint)
            => new(codepoint, new FontCollectionKey(FontStyle.Normal, FontWeight.Normal, FontStretch.Normal), null, "en-US");
    }
}
