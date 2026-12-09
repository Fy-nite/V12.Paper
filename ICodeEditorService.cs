namespace V12.Core.UI.Paper
{
    /// <summary>
    /// Host-facing control for the Paper/Origami code editor. The editor pak can
    /// resolve this from the registry by interface name, the same way it reaches
    /// <see cref="IUiTypography"/>, without taking a hard dependency on the
    /// renderer implementation.
    /// </summary>
    public interface ICodeEditorService
    {
        /// <summary>
        /// Move the caret to a one-based line/column and scroll it into view.
        /// Applied on the next emitted frame, so call it after the document text
        /// was pushed to the editor.
        /// </summary>
        void RevealLine(int line, int column = 0);
    }
}
