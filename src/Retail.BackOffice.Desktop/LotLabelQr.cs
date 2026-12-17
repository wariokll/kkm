using System.Text;

namespace Retail.BackOffice.Desktop;

// Deliberately limited to the required interoperable symbol: QR version 4, EC level M, byte mode,
// fixed mask 0. Its 64 data codewords handle up to 62 ASCII bytes (a canonical LOT1 is at most 57).
// No generic QR/parser or package dependency is introduced.
internal static class LotLabelQr
{
    private const int Size = 33;
    private const int DataCodewords = 64;
    private const int BlockLength = 32;
    private const int ErrorCodewords = 18;

    internal static string Path(string ascii)
    {
        if (ascii.Length is < 1 or > 62 || ascii.Any(c => c is < ' ' or > '~'))
            throw new FormatException("Invalid LOT1 QR payload.");
        var payload = Encode(ascii);
        var modules = new bool[Size,Size];
        var function = new bool[Size,Size];

        void Set(int x,int y,bool black)
        {
            if (x < 0 || x >= Size || y < 0 || y >= Size) return;
            function[x,y] = true;
            modules[x,y] = black;
        }
        void Finder(int x,int y)
        {
            for (var dy = -4; dy <= 4; dy++)
                for (var dx = -4; dx <= 4; dx++)
                {
                    var distance = Math.Max(Math.Abs(dx),Math.Abs(dy));
                    Set(x+dx,y+dy,distance is not (2 or 4));
                }
        }
        for (var i = 0; i < Size; i++)
        {
            Set(6,i,i%2 == 0);
            Set(i,6,i%2 == 0);
        }
        Finder(3,3); Finder(Size-4,3); Finder(3,Size-4);
        for (var dy = -2; dy <= 2; dy++)
            for (var dx = -2; dx <= 2; dx++)
                Set(26+dx,26+dy,Math.Max(Math.Abs(dx),Math.Abs(dy)) != 1);
        // BCH-protected format for EC level M / mask pattern 0.
        const int format = 0x5412;
        static bool Bit(int source,int position) => ((source >> position) & 1) != 0;
        for (var i = 0; i <= 5; i++) Set(8,i,Bit(format,i));
        Set(8,7,Bit(format,6)); Set(8,8,Bit(format,7)); Set(7,8,Bit(format,8));
        for (var i = 9; i < 15; i++) Set(14-i,8,Bit(format,i));
        for (var i = 0; i < 8; i++) Set(Size-1-i,8,Bit(format,i));
        for (var i = 8; i < 15; i++) Set(8,Size-15+i,Bit(format,i));
        Set(8,Size-8,true);

        var bit = 0;
        for (var right = Size-1; right > 0; right -= 2)
        {
            if (right == 6) right = 5; // reserved timing column
            var upward = ((right+1) & 2) == 0;
            for (var vertical = 0; vertical < Size; vertical++)
            {
                var y = upward ? Size-1-vertical : vertical;
                for (var column = 0; column < 2; column++)
                {
                    var x = right-column;
                    if (function[x,y]) continue;
                    var data = bit < payload.Length*8 && Bit(payload[bit/8],7-bit%8);
                    modules[x,y] = data ^ ((x+y)%2 == 0);
                    bit++;
                }
            }
        }
        if (bit != payload.Length*8+7) throw new InvalidOperationException("Invalid QR layout.");

        var path = new StringBuilder(8000);
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                if (modules[x,y]) path.Append(FormattableString.Invariant($"M{x+4} {y+4}h1v1h-1z"));
        return path.ToString();
    }

    private static byte[] Encode(string value)
    {
        var padded = new byte[DataCodewords];
        var position = 0;
        void Append(int data,int bits)
        {
            for (var i = bits-1; i >= 0; i--, position++)
                if (((data >> i)&1) != 0) padded[position/8] |= (byte)(1 << (7-position%8));
        }
        Append(4,4);
        Append(value.Length,8);
        foreach (var character in value) Append(character,8);
        Append(0,Math.Min(4,padded.Length*8-position));
        while (position%8 != 0) Append(0,1);
        for (var pad = 0; position < padded.Length*8; pad++) Append(pad%2 == 0 ? 0xEC : 0x11,8);
        var g = Divisor();
        var error1 = Remainder(padded.AsSpan(0,BlockLength),g);
        var error2 = Remainder(padded.AsSpan(BlockLength),g);
        var result = new byte[DataCodewords+2*ErrorCodewords];
        for (var i = 0; i < BlockLength; i++)
        {
            result[i*2] = padded[i];
            result[i*2+1] = padded[i+BlockLength];
        }
        for (var i = 0; i < ErrorCodewords; i++)
        {
            result[DataCodewords+i*2] = error1[i];
            result[DataCodewords+i*2+1] = error2[i];
        }
        return result;
    }

    private static byte[] Divisor()
    {
        var coefficients = new byte[ErrorCodewords];
        coefficients[^1] = 1;
        byte root = 1;
        for (var i = 0; i < ErrorCodewords; i++, root = Multiply(root,2))
            for (var j = 0; j < ErrorCodewords; j++)
            {
                coefficients[j] = Multiply(coefficients[j],root);
                if (j+1 < ErrorCodewords) coefficients[j] ^= coefficients[j+1];
            }
        return coefficients;
    }

    private static byte[] Remainder(ReadOnlySpan<byte> data,byte[] divisor)
    {
        var result = new byte[ErrorCodewords];
        foreach (var next in data)
        {
            var factor = (byte)(next ^ result[0]);
            for (var i = 0; i < ErrorCodewords; i++)
                result[i] = (byte)((i+1 < ErrorCodewords ? result[i+1] : 0) ^ Multiply(divisor[i],factor));
        }
        return result;
    }

    private static byte Multiply(byte a,byte b)
    {
        var product = 0;
        for (var i = 7; i >= 0; i--)
            product = (product << 1) ^ ((product >> 7)*0x11D) ^ (((b >> i)&1)*a);
        return (byte)product;
    }
}
