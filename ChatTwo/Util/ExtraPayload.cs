namespace ChatTwo.Util;

public static class ColorPayload
{
    private const byte StartByte = 2;

    public static bool TryParse(ReadOnlySpan<byte> data, out bool enabled, out uint color)
        => TryParse(data, out enabled, out color, out _);

    public static bool TryParse(ReadOnlySpan<byte> data, out bool enabled, out uint color, out uint unshiftedColor)
    {
        enabled = false;
        color = 0;
        unshiftedColor = 0;

        if (data.Length < 4 || data[0] != StartByte || data[1] != 0x13)
            return false;

        // data[2] is the length byte
        var typeByte = data[3];
        switch (typeByte)
        {
            case 0xEC:
                enabled = false;
                return true;
            case 0xE9:
                if (data.Length < 5)
                    return false;
                var param = data[4];
                var globalValue = (uint)GlobalParametersCache.GetValue(param - 2);
                enabled = true;
                unshiftedColor = globalValue;
                color = ColourUtil.ArgbToRgba(globalValue);
                return true;
            case >= 0xF0 and <= 0xFE:
                // From: https://github.com/NotAdam/Lumina/blob/master/src/Lumina/Text/Expressions/IntegerExpression.cs#L119-L128
                var mask = typeByte + 1;
                var idx = 4;
                var argbValue = 0u;

                if ((mask & 8) != 0)
                {
                    if (idx >= data.Length || data[idx] == 0)
                        throw new ArgumentException("Encountered premature end of input (unexpected EOF).", nameof(data));
                    argbValue |= (uint)data[idx++] << 24;
                }
                else
                {
                    argbValue |= 0xFF000000u;
                }

                if ((mask & 4) != 0)
                {
                    if (idx >= data.Length || data[idx] == 0)
                        throw new ArgumentException("Encountered premature end of input (unexpected EOF).", nameof(data));
                    argbValue |= (uint)data[idx++] << 16;
                }

                if ((mask & 2) != 0)
                {
                    if (idx >= data.Length || data[idx] == 0)
                        throw new ArgumentException("Encountered premature end of input (unexpected EOF).", nameof(data));
                    argbValue |= (uint)data[idx++] << 8;
                }

                if ((mask & 1) != 0)
                {
                    if (idx >= data.Length || data[idx] == 0)
                        throw new ArgumentException("Encountered premature end of input (unexpected EOF).", nameof(data));
                    argbValue |= data[idx++];
                }

                enabled = true;
                color = ColourUtil.ArgbToRgba(argbValue);
                return true;
            default:
                return false;
        }
    }
}