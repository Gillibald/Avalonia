namespace Avalonia.Media.Fonts
{
    /// <summary>
    /// Font memory several glyph typefaces can hold at once, such as a face and the simulated
    /// variants of it.
    /// </summary>
    internal interface ISharedFontMemory : IFontMemory
    {
        /// <summary>
        /// Gets another reference to the same font data. Each reference is disposed on its own.
        /// </summary>
        IFontMemory Share();
    }
}
