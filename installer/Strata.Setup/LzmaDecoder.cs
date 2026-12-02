using System;
using System.IO;

namespace Strata.Setup;

/// <summary>
/// Descompresor LZMA (el de 7-Zip; basado en LzmaSpec de Igor Pavlov, dominio público) para flujos
/// "raw" de tamaño conocido, como los que escribe <c>xz --format=raw --lzma1=...</c>. Escribe en un
/// <see cref="Stream"/> por bloques; la ventana es el diccionario (o el tamaño total si es menor).
/// </summary>
internal sealed class LzmaDecoder
{
    private const int NumStates = 12;
    private const int NumPosBitsMax = 4;
    private const int NumLenToPosStates = 4;
    private const int NumAlignBits = 4;
    private const int StartPosModelIndex = 4;
    private const int EndPosModelIndex = 14;
    private const int NumFullDistances = 1 << (EndPosModelIndex >> 1);
    private const int MatchMinLen = 2;
    private const int ProbInit = 1024;

    private readonly Stream _in;
    private readonly byte[] _inBuf = new byte[1 << 16];
    private int _inPos, _inLen;
    private uint _range = 0xFFFFFFFF, _code;

    private readonly byte[] _win;
    private int _winPos;
    private long _flushedTo;
    private bool _full;

    private readonly int _lc, _lp, _pb;
    private readonly ushort[] _literal;
    private readonly ushort[] _isMatch = new ushort[NumStates << NumPosBitsMax];
    private readonly ushort[] _isRep = new ushort[NumStates];
    private readonly ushort[] _isRepG0 = new ushort[NumStates];
    private readonly ushort[] _isRepG1 = new ushort[NumStates];
    private readonly ushort[] _isRepG2 = new ushort[NumStates];
    private readonly ushort[] _isRep0Long = new ushort[NumStates << NumPosBitsMax];
    private readonly ushort[] _posSlot = new ushort[NumLenToPosStates << 6];
    private readonly ushort[] _posDecoders = new ushort[1 + NumFullDistances - EndPosModelIndex];
    private readonly ushort[] _align = new ushort[1 << NumAlignBits];
    private readonly LenDecoder _len = new(), _repLen = new();

    public LzmaDecoder(Stream input, int lc, int lp, int pb, int dictSize, long outSize)
    {
        _in = input;
        _lc = lc; _lp = lp; _pb = pb;
        _literal = new ushort[0x300 << (lc + lp)];
        _win = new byte[(int)Math.Max(4096, Math.Min(dictSize, outSize))];
        foreach (var a in new[] { _literal, _isMatch, _isRep, _isRepG0, _isRepG1, _isRepG2, _isRep0Long, _posSlot, _posDecoders, _align })
            Init(a);
    }

    private static void Init(ushort[] probs)
    {
        for (int i = 0; i < probs.Length; i++) probs[i] = ProbInit;
    }

    private byte ReadByte()
    {
        if (_inPos == _inLen)
        {
            _inLen = _in.Read(_inBuf, 0, _inBuf.Length);
            _inPos = 0;
            if (_inLen <= 0) throw new InvalidDataException("Datos comprimidos incompletos");
        }
        return _inBuf[_inPos++];
    }

    private uint DecodeDirect(int numBits)
    {
        uint res = 0;
        do
        {
            _range >>= 1;
            _code -= _range;
            uint t = 0 - (_code >> 31);
            _code += _range & t;
            if (_code == _range) throw new InvalidDataException("Datos comprimidos dañados");
            if (_range < (1u << 24)) { _range <<= 8; _code = (_code << 8) | ReadByte(); }
            res = (res << 1) + (t + 1);
        } while (--numBits != 0);
        return res;
    }

    private int DecodeBit(ushort[] probs, int i)
    {
        uint v = probs[i];
        uint bound = (_range >> 11) * v;
        int bit;
        if (_code < bound)
        {
            v += ((1u << 11) - v) >> 5;
            _range = bound;
            bit = 0;
        }
        else
        {
            v -= v >> 5;
            _code -= bound;
            _range -= bound;
            bit = 1;
        }
        probs[i] = (ushort)v;
        if (_range < (1u << 24)) { _range <<= 8; _code = (_code << 8) | ReadByte(); }
        return bit;
    }

    private int BitTree(ushort[] probs, int offset, int numBits)
    {
        int m = 1;
        for (int i = 0; i < numBits; i++) m = (m << 1) + DecodeBit(probs, offset + m);
        return m - (1 << numBits);
    }

    private int BitTreeReverse(ushort[] probs, int offset, int numBits)
    {
        int m = 1, sym = 0;
        for (int i = 0; i < numBits; i++)
        {
            int bit = DecodeBit(probs, offset + m);
            m = (m << 1) + bit;
            sym |= bit << i;
        }
        return sym;
    }

    private sealed class LenDecoder
    {
        public readonly ushort[] Choice = new ushort[2];
        public readonly ushort[] Low = new ushort[1 << NumPosBitsMax << 3];
        public readonly ushort[] Mid = new ushort[1 << NumPosBitsMax << 3];
        public readonly ushort[] High = new ushort[1 << 8];

        public LenDecoder()
        {
            Init(Choice); Init(Low); Init(Mid); Init(High);
        }

        public int Decode(LzmaDecoder d, int posState)
        {
            if (d.DecodeBit(Choice, 0) == 0) return d.BitTree(Low, posState << 3, 3);
            if (d.DecodeBit(Choice, 1) == 0) return 8 + d.BitTree(Mid, posState << 3, 3);
            return 16 + d.BitTree(High, 0, 8);
        }
    }

    private int GetByte(int dist)
    {
        int i = _winPos - dist;
        if (i < 0) i += _win.Length;
        return _win[i];
    }

    private void Put(byte b, Stream output)
    {
        _win[_winPos++] = b;
        if (_winPos == _win.Length)
        {
            output.Write(_win, 0, _winPos);
            _winPos = 0;
            _full = true;
        }
    }

    /// <summary>Descomprime <paramref name="outSize"/> bytes en <paramref name="output"/>.</summary>
    public void Decode(Stream output, long outSize)
    {
        if (ReadByte() != 0) throw new InvalidDataException("Datos comprimidos dañados");
        for (int i = 0; i < 4; i++) _code = (_code << 8) | ReadByte();
        if (_code == _range) throw new InvalidDataException("Datos comprimidos dañados");

        uint rep0 = 0, rep1 = 0, rep2 = 0, rep3 = 0;
        int state = 0;
        long pos = 0;
        int pbMask = (1 << _pb) - 1, lpMask = (1 << _lp) - 1;
        byte prev = 0;

        while (pos < outSize)
        {
            int posState = (int)pos & pbMask;
            if (DecodeBit(_isMatch, (state << NumPosBitsMax) + posState) == 0)
            {
                int litState = ((((int)pos & lpMask) << _lc) + (prev >> (8 - _lc)));
                int baseIdx = 0x300 * litState;
                int sym = 1;
                if (state >= 7)
                {
                    int matchByte = GetByte((int)rep0 + 1);
                    do
                    {
                        int matchBit = (matchByte >> 7) & 1;
                        matchByte <<= 1;
                        int bit = DecodeBit(_literal, baseIdx + ((1 + matchBit) << 8) + sym);
                        sym = (sym << 1) | bit;
                        if (matchBit != bit) break;
                    } while (sym < 0x100);
                }
                while (sym < 0x100) sym = (sym << 1) | DecodeBit(_literal, baseIdx + sym);
                prev = (byte)sym;
                Put(prev, output);
                pos++;
                state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                continue;
            }

            int len;
            if (DecodeBit(_isRep, state) != 0)
            {
                if (pos == 0) throw new InvalidDataException("Datos comprimidos dañados");
                if (DecodeBit(_isRepG0, state) == 0)
                {
                    if (DecodeBit(_isRep0Long, (state << NumPosBitsMax) + posState) == 0)
                    {
                        state = state < 7 ? 9 : 11;
                        prev = (byte)GetByte((int)rep0 + 1);
                        Put(prev, output);
                        pos++;
                        continue;
                    }
                }
                else
                {
                    uint dist;
                    if (DecodeBit(_isRepG1, state) == 0) dist = rep1;
                    else
                    {
                        if (DecodeBit(_isRepG2, state) == 0) dist = rep2;
                        else { dist = rep3; rep3 = rep2; }
                        rep2 = rep1;
                    }
                    rep1 = rep0;
                    rep0 = dist;
                }
                len = _repLen.Decode(this, posState);
                state = state < 7 ? 8 : 11;
            }
            else
            {
                rep3 = rep2; rep2 = rep1; rep1 = rep0;
                len = _len.Decode(this, posState);
                state = state < 7 ? 7 : 10;
                rep0 = DecodeDistance(len);
                if (rep0 == 0xFFFFFFFF)
                {
                    if (pos == outSize) break;
                    throw new InvalidDataException("Datos comprimidos dañados");
                }
                if (rep0 >= _win.Length || (!_full && rep0 >= _winPos))
                    throw new InvalidDataException("Datos comprimidos dañados");
            }

            len += MatchMinLen;
            if (outSize - pos < len) throw new InvalidDataException("Datos comprimidos dañados");
            int src = _winPos - (int)rep0 - 1;
            if (src < 0) src += _win.Length;
            // Copia rápida cuando ni el origen ni el destino dan la vuelta a la ventana y no se solapan.
            if (src + len <= _win.Length && _winPos + len < _win.Length && (src + len <= _winPos || src >= _winPos + len))
            {
                Buffer.BlockCopy(_win, src, _win, _winPos, len);
                _winPos += len;
                prev = _win[_winPos - 1];
            }
            else
            {
                for (int i = 0; i < len; i++)
                {
                    prev = _win[src];
                    if (++src == _win.Length) src = 0;
                    Put(prev, output);
                }
            }
            pos += len;
        }
        if (_winPos > 0) output.Write(_win, 0, _winPos);
        _flushedTo = pos;
    }

    private uint DecodeDistance(int len)
    {
        int lenState = len > NumLenToPosStates - 1 ? NumLenToPosStates - 1 : len;
        int slot = BitTree(_posSlot, lenState << 6, 6);
        if (slot < 4) return (uint)slot;
        int numDirect = (slot >> 1) - 1;
        uint dist = (uint)((2 | (slot & 1)) << numDirect);
        if (slot < EndPosModelIndex)
            dist += (uint)BitTreeReverse(_posDecoders, (int)dist - slot, numDirect);
        else
        {
            dist += DecodeDirect(numDirect - NumAlignBits) << NumAlignBits;
            dist += (uint)BitTreeReverse(_align, 0, NumAlignBits);
        }
        return dist;
    }
}
