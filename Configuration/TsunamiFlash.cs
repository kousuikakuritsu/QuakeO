namespace QuakeO.Configuration;

internal sealed record TsunamiFlash(int FadeIn = 100, int On = 3000, int FadeOut = 500, int Off = 400)
{
    // A zero delay requests an animation frame. Null means steady illumination.
    public (double Opacity, double? DelayMs) Sample(double elapsedMs)
    {
        var litEnd = (double)FadeIn + On;
        var darkStart = litEnd + FadeOut;
        if (darkStart == 0 || (FadeIn == 0 && FadeOut == 0 && Off == 0))
            return (1, null);

        var phase = elapsedMs % (darkStart + Off);
        if (phase < FadeIn)
            return (phase / FadeIn, 0);
        if (phase < litEnd)
            return (1, litEnd - phase);
        if (phase < darkStart)
            return ((darkStart - phase) / FadeOut, 0);
        return (0, darkStart + Off - phase);
    }
}
