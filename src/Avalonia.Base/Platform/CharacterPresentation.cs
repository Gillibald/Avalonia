using Avalonia.Metadata;

namespace Avalonia.Platform
{
    /// <summary>
    /// The form in which a character that is both a symbol and an emoji is wanted, such as U+231A WATCH.
    /// </summary>
    [Unstable]
    public enum CharacterPresentation
    {
        /// <summary>
        /// No preference. The font system uses the form the character has by default.
        /// </summary>
        Default,

        /// <summary>
        /// A plain symbol in the color of the text, as U+FE0E after the character asks for.
        /// </summary>
        Text,

        /// <summary>
        /// A color emoji, as U+FE0F after the character asks for.
        /// </summary>
        Emoji
    }
}
