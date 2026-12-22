namespace Avalonia.Media.Fonts
{
    /// <summary>
    /// Identity of a face an <see cref="Avalonia.Platform.ISystemFontProvider"/> described.
    /// </summary>
    /// <remarks>
    /// A <see cref="FontCollectionKey"/> says what a request asks for, and two faces of a family can
    /// report the same one. This says which face answered it. The family name is part of it because
    /// the loaded glyph typeface carries the name, and the optical sizes of a font can be families of
    /// their own.
    /// </remarks>
    /// <param name="FamilyName">The system family name of the face.</param>
    /// <param name="Source">
    /// Where the font data comes from: a file path, or an object with value equality for data without one.
    /// </param>
    /// <param name="FaceIndex">The zero-based index of the face within the font file.</param>
    /// <param name="Instance">The axis values of a named instance of a variable font.</param>
    internal readonly record struct FontFaceId(string FamilyName, object Source, int FaceIndex,
        FontVariationSettings? Instance);
}
