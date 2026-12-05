namespace LenoDrive.Services;

/// <summary>
/// QuickXorHash, o hash que o OneDrive usa para identificar o conteúdo dos arquivos.
/// Portado da implementação de referência da Microsoft.
/// </summary>
public sealed class QuickXorHash
{
    private const int BitsInLastCell = 32;
    private const int Shift = 11;
    private const int WidthInBits = 160;

    private readonly ulong[] _data = new ulong[(WidthInBits - 1) / 64 + 1];
    private long _lengthSoFar;
    private int _shiftSoFar;

    public static async Task<string> ComputeFileAsync(string path, CancellationToken ct)
    {
        var hash = new QuickXorHash();
        var buffer = new byte[1024 * 1024];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, useAsync: true);
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            hash.Append(buffer.AsSpan(0, read));
        return Convert.ToBase64String(hash.Finish());
    }

    public void Append(ReadOnlySpan<byte> array)
    {
        var cbSize = array.Length;
        unchecked
        {
            var vectorArrayIndex = _shiftSoFar / 64;
            var vectorOffset = _shiftSoFar % 64;
            var iterations = Math.Min(cbSize, WidthInBits);

            for (var i = 0; i < iterations; i++)
            {
                var isLastCell = vectorArrayIndex == _data.Length - 1;
                var bitsInVectorCell = isLastCell ? BitsInLastCell : 64;

                if (vectorOffset <= bitsInVectorCell - 8)
                {
                    for (var j = i; j < cbSize; j += WidthInBits)
                        _data[vectorArrayIndex] ^= (ulong)array[j] << vectorOffset;
                }
                else
                {
                    var index1 = vectorArrayIndex;
                    var index2 = isLastCell ? 0 : vectorArrayIndex + 1;
                    var low = bitsInVectorCell - vectorOffset;

                    byte xoredByte = 0;
                    for (var j = i; j < cbSize; j += WidthInBits)
                        xoredByte ^= array[j];

                    _data[index1] ^= (ulong)xoredByte << vectorOffset;
                    _data[index2] ^= (ulong)xoredByte >> low;
                }

                vectorOffset += Shift;
                while (vectorOffset >= bitsInVectorCell)
                {
                    vectorArrayIndex = isLastCell ? 0 : vectorArrayIndex + 1;
                    vectorOffset -= bitsInVectorCell;
                }
            }

            _shiftSoFar = (_shiftSoFar + Shift * (cbSize % WidthInBits)) % WidthInBits;
        }
        _lengthSoFar += cbSize;
    }

    public byte[] Finish()
    {
        var rgb = new byte[(WidthInBits - 1) / 8 + 1];
        for (var i = 0; i < _data.Length - 1; i++)
            BitConverter.GetBytes(_data[i]).CopyTo(rgb, i * 8);

        var last = BitConverter.GetBytes(_data[^1]);
        var lastOffset = (_data.Length - 1) * 8;
        Array.Copy(last, 0, rgb, lastOffset, rgb.Length - lastOffset);

        var lengthBytes = BitConverter.GetBytes(_lengthSoFar);
        for (var i = 0; i < lengthBytes.Length; i++)
            rgb[WidthInBits / 8 - lengthBytes.Length + i] ^= lengthBytes[i];

        return rgb;
    }
}
