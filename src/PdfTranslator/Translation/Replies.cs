namespace PdfTranslator;

sealed record TextBlockResult(int[] Lines, string Align, string Text);
sealed record TextReply(TextBlockResult[] Blocks);
sealed record PixelBox(float X1, float Y1, float X2, float Y2);
sealed record ImageItem(PixelBox[] Lines, string Source, string Text, string Align, bool Bold);
sealed record ImageReply(ImageItem[] Items);
sealed record Term(string Source, string Target);
sealed record Title(int I, string T);
sealed record TitleReply(Title[] Titles);
sealed record TermReply(Term[] Terms, Term[]? Labels = null);
