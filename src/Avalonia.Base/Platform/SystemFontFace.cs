using System.Diagnostics.CodeAnalysis;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Metadata;

namespace Avalonia.Platform
{
    /// <summary>
    /// Describes one face of a system font: its family name, its properties without any simulation,
    /// and where its font data is. An <see cref="ISystemFontProvider"/> returns descriptors, and the
    /// font system loads the faces it uses.
    /// </summary>
    [Unstable]
    public class SystemFontFace
    {
        /// <summary>
        /// Initializes a descriptor for a face of a font file.
        /// </summary>
        /// <param name="familyName">The system family name of the face.</param>
        /// <param name="style">The designed font style.</param>
        /// <param name="weight">The designed font weight.</param>
        /// <param name="stretch">The designed font stretch.</param>
        /// <param name="filePath">The path of the font file.</param>
        /// <param name="faceIndex">The zero-based index of the face within the font file.</param>
        /// <param name="postScriptName">The PostScript name of the face, if known.</param>
        /// <param name="variationSettings">The axis values of a named instance of a variable font.</param>
        public SystemFontFace(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
            string filePath, int faceIndex, string? postScriptName = null,
            FontVariationSettings? variationSettings = null)
            : this(familyName, style, weight, stretch)
        {
            FilePath = filePath;
            FaceIndex = faceIndex;
            PostScriptName = postScriptName;
            VariationSettings = variationSettings;
        }

        internal SystemFontFace(string familyName, FontStyle style, FontWeight weight, FontStretch stretch)
        {
            FamilyName = familyName;
            Style = style;
            Weight = weight;
            Stretch = stretch;
        }

        /// <summary>
        /// Gets the system family name of the face.
        /// </summary>
        public string FamilyName { get; }

        /// <summary>
        /// Gets the font style of the face, without any simulation.
        /// </summary>
        public FontStyle Style { get; }

        /// <summary>
        /// Gets the font weight of the face, without any simulation.
        /// </summary>
        public FontWeight Weight { get; }

        /// <summary>
        /// Gets the font stretch of the face.
        /// </summary>
        public FontStretch Stretch { get; }

        /// <summary>
        /// Gets the path of the font file, or <see langword="null"/> when the platform does not
        /// report one.
        /// </summary>
        public string? FilePath { get; }

        /// <summary>
        /// Gets the zero-based index of the face within the font file.
        /// </summary>
        public int FaceIndex { get; }

        /// <summary>
        /// Gets the PostScript name of the face, if known.
        /// </summary>
        public string? PostScriptName { get; }

        /// <summary>
        /// Gets the axis values of the instance of a variable font the face is, or
        /// <see langword="null"/> for a static font and the default instance.
        /// </summary>
        public FontVariationSettings? VariationSettings { get; }

        /// <summary>
        /// Gets the identity of the face among all system fonts.
        /// </summary>
        internal FontFaceId Id => new(FamilyName, Source, FaceIndex, VariationSettings);

        /// <summary>
        /// Gets what identifies the font data within <see cref="Id"/>. A descriptor without a file path
        /// that does not override it is only equal to itself.
        /// </summary>
        internal virtual object Source => (object?)FilePath ?? this;

        /// <summary>
        /// Opens the font data of the face. The caller owns the result.
        /// </summary>
        public bool TryOpenFontMemory([NotNullWhen(true)] out IFontMemory? fontMemory)
            => TryOpenFontMemoryCore(out fontMemory);

        /// <summary>
        /// Opens the font data of the face where it does not come from <see cref="FilePath"/>.
        /// </summary>
        internal virtual bool TryOpenFontMemoryCore([NotNullWhen(true)] out IFontMemory? fontMemory)
        {
            fontMemory = null;

            if (FilePath is null || !SfntFace.TryLoad(FilePath, FaceIndex, out var face))
            {
                return false;
            }

            fontMemory = face;

            return true;
        }
    }
}
