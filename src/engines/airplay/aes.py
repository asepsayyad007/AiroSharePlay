"""Pure-Python AES-128 (ECB, CTR, CBC-decrypt) using precomputed 32-bit T-tables.

Runs without external C extension DLLs inside AiroSharePlay.
"""
import struct

_SBOX = (
    0x63, 0x7c, 0x77, 0x7b, 0xf2, 0x6b, 0x6f, 0xc5, 0x30, 0x01, 0x67, 0x2b, 0xfe, 0xd7, 0xab, 0x76,
    0xca, 0x82, 0xc9, 0x7d, 0xfa, 0x59, 0x47, 0xf0, 0xad, 0xd4, 0xa2, 0xaf, 0x9c, 0xa4, 0x72, 0xc0,
    0xb7, 0xfd, 0x93, 0x26, 0x36, 0x3f, 0xf7, 0xcc, 0x34, 0xa5, 0xe5, 0xf1, 0x71, 0xd8, 0x31, 0x15,
    0x04, 0xc7, 0x23, 0xc3, 0x18, 0x96, 0x05, 0x9a, 0x07, 0x12, 0x80, 0xe2, 0xeb, 0x27, 0xb2, 0x75,
    0x09, 0x83, 0x2c, 0x1a, 0x1b, 0x6e, 0x5a, 0xa0, 0x52, 0x3b, 0xd6, 0xb3, 0x29, 0xe3, 0x2f, 0x84,
    0x53, 0xd1, 0x00, 0xed, 0x20, 0xfc, 0xb1, 0x5b, 0x6a, 0xcb, 0xbe, 0x39, 0x4a, 0x4c, 0x58, 0xcf,
    0xd0, 0xef, 0xaa, 0xfb, 0x43, 0x4d, 0x33, 0x85, 0x45, 0xf9, 0x02, 0x7f, 0x50, 0x3c, 0x9f, 0xa8,
    0x51, 0xa3, 0x40, 0x8f, 0x92, 0x9d, 0x38, 0xf5, 0xbc, 0xb6, 0xda, 0x21, 0x10, 0xff, 0xf3, 0xd2,
    0xcd, 0x0c, 0x13, 0xec, 0x5f, 0x97, 0x44, 0x17, 0xc4, 0xa7, 0x7e, 0x3d, 0x64, 0x5d, 0x19, 0x73,
    0x60, 0x81, 0x4f, 0xdc, 0x22, 0x2a, 0x90, 0x88, 0x46, 0xee, 0xb8, 0x14, 0xde, 0x5e, 0x0b, 0xdb,
    0xe0, 0x32, 0x3a, 0x0a, 0x49, 0x06, 0x24, 0x5c, 0xc2, 0xd3, 0xac, 0x62, 0x91, 0x95, 0xe4, 0x79,
    0xe7, 0xc8, 0x37, 0x6d, 0x8d, 0xd5, 0x4e, 0xa9, 0x6c, 0x56, 0xf4, 0xea, 0x65, 0x7a, 0xae, 0x08,
    0xba, 0x78, 0x25, 0x2e, 0x1c, 0xa6, 0xb4, 0xc6, 0xe8, 0xdd, 0x74, 0x1f, 0x4b, 0xbd, 0x8b, 0x8a,
    0x70, 0x3e, 0xb5, 0x66, 0x48, 0x03, 0xf6, 0x0e, 0x61, 0x35, 0x57, 0xb9, 0x86, 0xc1, 0x1d, 0x9e,
    0xe1, 0xf8, 0x98, 0x11, 0x69, 0xd9, 0x8e, 0x94, 0x9b, 0x1e, 0x87, 0xe9, 0xce, 0x55, 0x28, 0xdf,
    0x8c, 0xa1, 0x89, 0x0d, 0xbf, 0xe6, 0x42, 0x68, 0x41, 0x99, 0x2d, 0x0f, 0xb0, 0x54, 0xbb, 0x16,
)

_INV_SBOX = [0] * 256
for _i, _v in enumerate(_SBOX):
    _INV_SBOX[_v] = _i
_INV_SBOX = tuple(_INV_SBOX)

_RCON = (0x01000000, 0x02000000, 0x04000000, 0x08000000, 0x10000000,
         0x20000000, 0x40000000, 0x80000000, 0x1b000000, 0x36000000)


def _xtime(a: int) -> int:
    return ((a << 1) ^ 0x1b) & 0xff if a & 0x80 else (a << 1)


def _mul(a: int, b: int) -> int:
    r = 0
    for _ in range(8):
        if b & 1:
            r ^= a
        hi = a & 0x80
        a = (a << 1) & 0xff
        if hi:
            a ^= 0x1b
        b >>= 1
    return r


def _build_tables():
    t0, t1, t2, t3 = [], [], [], []
    d0, d1, d2, d3 = [], [], [], []
    for x in range(256):
        s = _SBOX[x]
        s2 = _xtime(s)
        s3 = s2 ^ s
        w = (s2 << 24) | (s << 16) | (s << 8) | s3
        t0.append(w)
        t1.append(((w >> 8) | (w << 24)) & 0xffffffff)
        t2.append(((w >> 16) | (w << 16)) & 0xffffffff)
        t3.append(((w >> 24) | (w << 8)) & 0xffffffff)

        si = _INV_SBOX[x]
        wi = (_mul(si, 14) << 24) | (_mul(si, 9) << 16) | (_mul(si, 13) << 8) | _mul(si, 11)
        d0.append(wi)
        d1.append(((wi >> 8) | (wi << 24)) & 0xffffffff)
        d2.append(((wi >> 16) | (wi << 16)) & 0xffffffff)
        d3.append(((wi >> 24) | (wi << 8)) & 0xffffffff)
    return tuple(t0), tuple(t1), tuple(t2), tuple(t3), tuple(d0), tuple(d1), tuple(d2), tuple(d3)


_T0, _T1, _T2, _T3, _D0, _D1, _D2, _D3 = _build_tables()
_U4 = struct.Struct('>4I')


def _expand_enc_key(key: bytes) -> tuple[int, ...]:
    if len(key) != 16:
        raise ValueError("AES-128 requires a 16-byte key")
    rk = list(_U4.unpack(key))
    s = _SBOX
    for i in range(10):
        t = rk[-1]
        t = ((s[(t >> 16) & 255] << 24) |
             (s[(t >> 8) & 255] << 16) |
             (s[t & 255] << 8) |
             s[(t >> 24) & 255]) ^ _RCON[i]
        rk.append(rk[-4] ^ t)
        rk.append(rk[-4] ^ rk[-1])
        rk.append(rk[-4] ^ rk[-1])
        rk.append(rk[-4] ^ rk[-1])
    return tuple(rk)


def _expand_dec_key(key: bytes) -> tuple[int, ...]:
    ek = _expand_enc_key(key)
    dk = list(ek)
    s = _SBOX
    d0, d1, d2, d3 = _D0, _D1, _D2, _D3
    # Reverse round keys and apply InvMixColumns to middle 9 rounds
    for r in range(11):
        base = (10 - r) * 4
        for j in range(4):
            w = ek[base + j]
            if 0 < r < 10:
                w = (d0[s[(w >> 24) & 255]] ^
                     d1[s[(w >> 16) & 255]] ^
                     d2[s[(w >> 8) & 255]] ^
                     d3[s[w & 255]])
            dk[r * 4 + j] = w
    return tuple(dk)


def _make_enc_block(rk: tuple[int, ...]):
    (k0, k1, k2, k3, k4, k5, k6, k7, k8, k9, k10, k11,
     k12, k13, k14, k15, k16, k17, k18, k19, k20, k21, k22, k23,
     k24, k25, k26, k27, k28, k29, k30, k31, k32, k33, k34, k35,
     k36, k37, k38, k39, k40, k41, k42, k43) = rk
    t0, t1, t2, t3, s = _T0, _T1, _T2, _T3, _SBOX

    def enc(s0: int, s1: int, s2: int, s3: int):
        s0 ^= k0; s1 ^= k1; s2 ^= k2; s3 ^= k3
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k4, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k5, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k6, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k7
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k8, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k9, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k10, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k11
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k12, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k13, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k14, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k15
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k16, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k17, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k18, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k19
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k20, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k21, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k22, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k23
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k24, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k25, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k26, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k27
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k28, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k29, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k30, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k31
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k32, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k33, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k34, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k35
        s0, s1, s2, s3 = t0[s0 >> 24] ^ t1[(s1 >> 16) & 255] ^ t2[(s2 >> 8) & 255] ^ t3[s3 & 255] ^ k36, t0[s1 >> 24] ^ t1[(s2 >> 16) & 255] ^ t2[(s3 >> 8) & 255] ^ t3[s0 & 255] ^ k37, t0[s2 >> 24] ^ t1[(s3 >> 16) & 255] ^ t2[(s0 >> 8) & 255] ^ t3[s1 & 255] ^ k38, t0[s3 >> 24] ^ t1[(s0 >> 16) & 255] ^ t2[(s1 >> 8) & 255] ^ t3[s2 & 255] ^ k39
        return (
            ((s[s0 >> 24] << 24) | (s[(s1 >> 16) & 255] << 16) | (s[(s2 >> 8) & 255] << 8) | s[s3 & 255]) ^ k40,
            ((s[s1 >> 24] << 24) | (s[(s2 >> 16) & 255] << 16) | (s[(s3 >> 8) & 255] << 8) | s[s0 & 255]) ^ k41,
            ((s[s2 >> 24] << 24) | (s[(s3 >> 16) & 255] << 16) | (s[(s0 >> 8) & 255] << 8) | s[s1 & 255]) ^ k42,
            ((s[s3 >> 24] << 24) | (s[(s0 >> 16) & 255] << 16) | (s[(s1 >> 8) & 255] << 8) | s[s2 & 255]) ^ k43,
        )
    return enc


import ctypes
import ctypes.util
import glob
import os
import struct
import sys


def _try_open_libcrypto(path: str):
    try:
        lib = ctypes.CDLL(path)
        lib.EVP_CIPHER_CTX_new.restype = ctypes.c_void_p
        lib.EVP_CIPHER_CTX_free.argtypes = [ctypes.c_void_p]
        lib.EVP_aes_128_ctr.restype = ctypes.c_void_p
        lib.EVP_aes_128_cbc.restype = ctypes.c_void_p
        lib.EVP_CIPHER_CTX_set_padding.argtypes = [ctypes.c_void_p, ctypes.c_int]
        lib.EVP_CIPHER_CTX_set_padding.restype = ctypes.c_int
        lib.EVP_DecryptInit_ex.argtypes = [
            ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_char_p, ctypes.c_char_p
        ]
        lib.EVP_DecryptInit_ex.restype = ctypes.c_int
        lib.EVP_DecryptUpdate.argtypes = [
            ctypes.c_void_p, ctypes.c_char_p, ctypes.POINTER(ctypes.c_int), ctypes.c_char_p, ctypes.c_int
        ]
        lib.EVP_DecryptUpdate.restype = ctypes.c_int
        return lib
    except OSError:
        return None


def _load_libcrypto():
    candidates = []
    exe_dir = os.path.dirname(os.path.abspath(sys.executable))
    for pat in ("libcrypto*.dll", "libcrypto*.so*", "libcrypto*.dylib"):
        candidates.extend(glob.glob(os.path.join(exe_dir, pat)))
        candidates.extend(glob.glob(os.path.join(exe_dir, "DLLs", pat)))
    for path in candidates:
        lib = _try_open_libcrypto(path)
        if lib:
            return lib
    found = ctypes.util.find_library("crypto")
    if found:
        return _try_open_libcrypto(found)
    return None


_LIBCRYPTO = _load_libcrypto()
_EVP_CTR = _LIBCRYPTO.EVP_aes_128_ctr() if _LIBCRYPTO else None
_EVP_CBC = _LIBCRYPTO.EVP_aes_128_cbc() if _LIBCRYPTO else None


class Aes128Ctr:
    """Streaming AES-128-CTR cipher (native OpenSSL AES-NI via libcrypto when available, else pure Python)."""

    def __init__(self, key: bytes, iv: bytes):
        if len(iv) != 16:
            raise ValueError("AES-128-CTR requires a 16-byte IV")
        self._ctx = None
        if _LIBCRYPTO and _EVP_CTR:
            ctx = _LIBCRYPTO.EVP_CIPHER_CTX_new()
            if ctx and _LIBCRYPTO.EVP_DecryptInit_ex(ctx, _EVP_CTR, None, key, iv) == 1:
                self._ctx = ctx
                self._buf = ctypes.create_string_buffer(65536)
                self._buf_len = 65536
                self._out_len = ctypes.c_int()
                return
            if ctx:
                _LIBCRYPTO.EVP_CIPHER_CTX_free(ctx)
        rk = _expand_enc_key(key)
        self._enc = _make_enc_block(rk)
        self._c0, self._c1, self._c2, self._c3 = _U4.unpack(iv)
        self._rem = b""

    def __del__(self):
        ctx = getattr(self, "_ctx", None)
        if ctx and _LIBCRYPTO:
            try:
                _LIBCRYPTO.EVP_CIPHER_CTX_free(ctx)
            except Exception:
                pass
            self._ctx = None

    def update(self, data: bytes) -> bytes:
        n = len(data)
        if n == 0:
            return b""
        ctx = self._ctx
        if ctx:
            if n + 16 > self._buf_len:
                new_sz = n + 4096
                self._buf = ctypes.create_string_buffer(new_sz)
                self._buf_len = new_sz
            if _LIBCRYPTO.EVP_DecryptUpdate(ctx, self._buf, ctypes.byref(self._out_len), data, n) == 1:
                return ctypes.string_at(self._buf, self._out_len.value)
        rem = self._rem
        if len(rem) >= n:
            ks = rem[:n]
            self._rem = rem[n:]
            return (int.from_bytes(data, "big") ^ int.from_bytes(ks, "big")).to_bytes(n, "big")

        need = n - len(rem)
        nblocks = (need + 15) // 16
        buf = bytearray(nblocks * 16)
        pack_into = _U4.pack_into
        enc = self._enc
        c0, c1, c2, c3 = self._c0, self._c1, self._c2, self._c3
        for off in range(0, nblocks * 16, 16):
            o0, o1, o2, o3 = enc(c0, c1, c2, c3)
            pack_into(buf, off, o0, o1, o2, o3)
            c3 = (c3 + 1) & 0xffffffff
            if c3 == 0:
                c2 = (c2 + 1) & 0xffffffff
                if c2 == 0:
                    c1 = (c1 + 1) & 0xffffffff
                    if c1 == 0:
                        c0 = (c0 + 1) & 0xffffffff
        self._c0, self._c1, self._c2, self._c3 = c0, c1, c2, c3

        full = rem + buf if rem else buf
        ks = memoryview(full)[:n]
        self._rem = bytes(memoryview(full)[n:])
        return (int.from_bytes(data, "big") ^ int.from_bytes(ks, "big")).to_bytes(n, "big")


class Aes128CbcDecryptor:
    """Reusable AES-128-CBC (no padding) decryptor for high-rate audio RTP packets."""

    def __init__(self, key: bytes, iv: bytes):
        if len(key) != 16 or len(iv) != 16:
            raise ValueError("AES-128-CBC requires a 16-byte key and IV")
        self._key = key
        self._iv = iv
        self._ctx = None
        if _LIBCRYPTO and _EVP_CBC:
            ctx = _LIBCRYPTO.EVP_CIPHER_CTX_new()
            if ctx and _LIBCRYPTO.EVP_DecryptInit_ex(ctx, _EVP_CBC, None, key, iv) == 1:
                _LIBCRYPTO.EVP_CIPHER_CTX_set_padding(ctx, 0)
                self._ctx = ctx
                self._buf_len = 4096
                self._buf = ctypes.create_string_buffer(self._buf_len)
                self._out_len = ctypes.c_int()
                return
            if ctx:
                _LIBCRYPTO.EVP_CIPHER_CTX_free(ctx)

    def __del__(self):
        ctx = getattr(self, "_ctx", None)
        if ctx and _LIBCRYPTO:
            try:
                _LIBCRYPTO.EVP_CIPHER_CTX_free(ctx)
            except Exception:
                pass
            self._ctx = None

    def decrypt(self, data: bytes) -> bytes:
        whole = len(data) & ~15
        if whole == 0:
            return data
        ctx = self._ctx
        if ctx:
            if whole + 16 > self._buf_len:
                self._buf_len = whole + 256
                self._buf = ctypes.create_string_buffer(self._buf_len)
            if (_LIBCRYPTO.EVP_DecryptInit_ex(ctx, None, None, None, self._iv) == 1 and
                    _LIBCRYPTO.EVP_DecryptUpdate(ctx, self._buf, ctypes.byref(self._out_len), data, whole) == 1):
                dec = ctypes.string_at(self._buf, self._out_len.value)
                return dec + data[whole:] if whole < len(data) else dec
        return aes128_cbc_decrypt_nopad(self._key, self._iv, data)


def aes128_cbc_decrypt_nopad(key: bytes, iv: bytes, data: bytes) -> bytes:
    """Decrypt whole 16-byte blocks with AES-128-CBC (no padding) and leave any trailing partial bytes plain."""
    if len(iv) != 16:
        raise ValueError("AES-128-CBC requires a 16-byte IV")
    whole = len(data) & ~15
    if whole == 0:
        return data
    if _LIBCRYPTO and _EVP_CBC:
        ctx = _LIBCRYPTO.EVP_CIPHER_CTX_new()
        if ctx:
            try:
                if _LIBCRYPTO.EVP_DecryptInit_ex(ctx, _EVP_CBC, None, key, iv) == 1:
                    _LIBCRYPTO.EVP_CIPHER_CTX_set_padding(ctx, 0)
                    out = ctypes.create_string_buffer(whole + 16)
                    out_len = ctypes.c_int()
                    if _LIBCRYPTO.EVP_DecryptUpdate(ctx, out, ctypes.byref(out_len), data[:whole], whole) == 1:
                        dec = ctypes.string_at(out, out_len.value)
                        return dec + data[whole:] if whole < len(data) else dec
            finally:
                _LIBCRYPTO.EVP_CIPHER_CTX_free(ctx)
    dk = _expand_dec_key(key)
    d0, d1, d2, d3, si = _D0, _D1, _D2, _D3, _INV_SBOX
    unpack_from = _U4.unpack_from
    pack_into = _U4.pack_into
    p0, p1, p2, p3 = _U4.unpack(iv)
    out = bytearray(whole)
    for off in range(0, whole, 16):
        b0, b1, b2, b3 = unpack_from(data, off)
        s0, s1, s2, s3 = b0 ^ dk[0], b1 ^ dk[1], b2 ^ dk[2], b3 ^ dk[3]
        for i in range(4, 40, 4):
            s0, s1, s2, s3 = (
                d0[s0 >> 24] ^ d1[(s3 >> 16) & 255] ^ d2[(s2 >> 8) & 255] ^ d3[s1 & 255] ^ dk[i],
                d0[s1 >> 24] ^ d1[(s0 >> 16) & 255] ^ d2[(s3 >> 8) & 255] ^ d3[s2 & 255] ^ dk[i + 1],
                d0[s2 >> 24] ^ d1[(s1 >> 16) & 255] ^ d2[(s0 >> 8) & 255] ^ d3[s3 & 255] ^ dk[i + 2],
                d0[s3 >> 24] ^ d1[(s2 >> 16) & 255] ^ d2[(s1 >> 8) & 255] ^ d3[s0 & 255] ^ dk[i + 3],
            )
        o0 = (((si[s0 >> 24] << 24) | (si[(s3 >> 16) & 255] << 16) | (si[(s2 >> 8) & 255] << 8) | si[s1 & 255]) ^ dk[40]) ^ p0
        o1 = (((si[s1 >> 24] << 24) | (si[(s0 >> 16) & 255] << 16) | (si[(s3 >> 8) & 255] << 8) | si[s2 & 255]) ^ dk[41]) ^ p1
        o2 = (((si[s2 >> 24] << 24) | (si[(s1 >> 16) & 255] << 16) | (si[(s0 >> 8) & 255] << 8) | si[s3 & 255]) ^ dk[42]) ^ p2
        o3 = (((si[s3 >> 24] << 24) | (si[(s2 >> 16) & 255] << 16) | (si[(s1 >> 8) & 255] << 8) | si[s0 & 255]) ^ dk[43]) ^ p3
        pack_into(out, off, o0, o1, o2, o3)
        p0, p1, p2, p3 = b0, b1, b2, b3
    return bytes(out) + data[whole:] if whole < len(data) else bytes(out)
