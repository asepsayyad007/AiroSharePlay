"""Pure-Python Ed25519 (RFC 8032) and X25519 (RFC 7748) for AirPlay legacy pairing."""
import hashlib
import os

# ---- X25519 (RFC 7748)

_P25519 = (1 << 255) - 19
_A24 = 121665


def _x25519_clamp(k: bytes) -> int:
    b = bytearray(k)
    b[0] &= 248
    b[31] &= 127
    b[31] |= 64
    return int.from_bytes(b, "little")


def x25519_keygen():
    sk = os.urandom(32)
    pk = x25519(sk, (9).to_bytes(32, "little"))
    return sk, pk


def x25519(scalar: bytes, u_bytes: bytes) -> bytes:
    if len(scalar) != 32 or len(u_bytes) != 32:
        raise ValueError("X25519 inputs must be 32 bytes")
    p = _P25519
    k = _x25519_clamp(scalar)
    u_arr = bytearray(u_bytes)
    u_arr[31] &= 127
    u = int.from_bytes(u_arr, "little") % p

    x_1 = u
    x_2 = 1
    z_2 = 0
    x_3 = u
    z_3 = 1
    swap = 0

    for t in range(254, -1, -1):
        k_t = (k >> t) & 1
        swap ^= k_t
        if swap:
            x_2, x_3 = x_3, x_2
            z_2, z_3 = z_3, z_2
        swap = k_t

        A = (x_2 + z_2) % p
        AA = (A * A) % p
        B = (x_2 - z_2) % p
        BB = (B * B) % p
        E = (AA - BB) % p
        C = (x_3 + z_3) % p
        D = (x_3 - z_3) % p
        DA = (D * A) % p
        CB = (C * B) % p
        x_3 = pow((DA + CB) % p, 2, p)
        z_3 = (x_1 * pow((DA - CB) % p, 2, p)) % p
        x_2 = (AA * BB) % p
        z_2 = (E * (AA + _A24 * E)) % p

    if swap:
        x_2, x_3 = x_3, x_2
        z_2, z_3 = z_3, z_2

    res = (x_2 * pow(z_2, p - 2, p)) % p
    return res.to_bytes(32, "little")


# ---- Ed25519 (RFC 8032)

_Q = 2**255 - 19
_L = 2**252 + 27742317777372353535851937790883648493
_D = (-121665 * pow(121666, _Q - 2, _Q)) % _Q
_I = pow(2, (_Q - 1) // 4, _Q)


def _ed_recover_x(y: int, sign: int) -> int | None:
    if y >= _Q:
        return None
    x2 = (y * y - 1) * pow(_D * y * y + 1, _Q - 2, _Q) % _Q
    if x2 == 0:
        return None if sign else 0
    x = pow(x2, (_Q + 3) // 8, _Q)
    if (x * x - x2) % _Q != 0:
        x = (x * _I) % _Q
    if (x * x - x2) % _Q != 0:
        return None
    if (x & 1) != sign:
        x = _Q - x
    return x


_BY = (4 * pow(5, _Q - 2, _Q)) % _Q
_BX = _ed_recover_x(_BY, 0)
_B = (_BX, _BY, 1, (_BX * _BY) % _Q)


def _ed_add(p1, p2):
    x1, y1, z1, t1 = p1
    x2, y2, z2, t2 = p2
    q = _Q
    a = ((y1 - x1) * (y2 - x2)) % q
    b = ((y1 + x1) * (y2 + x2)) % q
    c = (t1 * 2 * _D * t2) % q
    d = (z1 * 2 * z2) % q
    e = (b - a) % q
    f = (d - c) % q
    g = (d + c) % q
    h = (b + a) % q
    return ((e * f) % q, (g * h) % q, (f * g) % q, (e * h) % q)


def _ed_double(p1):
    x1, y1, z1, _ = p1
    q = _Q
    a = (x1 * x1) % q
    b = (y1 * y1) % q
    c = (2 * z1 * z1) % q
    h = (a + b) % q
    e = (h - ((x1 + y1) * (x1 + y1)) % q) % q
    g = (a - b) % q
    f = (c + g) % q
    return ((e * f) % q, (g * h) % q, (f * g) % q, (e * h) % q)


def _ed_scalarmult(pt, e: int):
    r = (0, 1, 1, 0)
    cur = pt
    while e > 0:
        if e & 1:
            r = _ed_add(r, cur)
        cur = _ed_double(cur)
        e >>= 1
    return r


def _ed_encode(pt) -> bytes:
    x, y, z, _ = pt
    zi = pow(z, _Q - 2, _Q)
    xp = (x * zi) % _Q
    yp = (y * zi) % _Q
    b = bytearray(yp.to_bytes(32, "little"))
    b[31] |= (xp & 1) << 7
    return bytes(b)


def _ed_decode(b: bytes):
    if len(b) != 32:
        return None
    arr = bytearray(b)
    sign = (arr[31] >> 7) & 1
    arr[31] &= 0x7f
    y = int.from_bytes(arr, "little")
    x = _ed_recover_x(y, sign)
    if x is None:
        return None
    return (x, y, 1, (x * y) % _Q)


def _ed_clamp_digest(seed: bytes):
    h = hashlib.sha512(seed).digest()
    a = bytearray(h[:32])
    a[0] &= 248
    a[31] &= 127
    a[31] |= 64
    return int.from_bytes(a, "little"), h[32:]


def ed25519_keygen():
    seed = os.urandom(32)
    return seed, ed25519_public(seed)


def ed25519_public(seed: bytes) -> bytes:
    a, _ = _ed_clamp_digest(seed)
    return _ed_encode(_ed_scalarmult(_B, a))


def ed25519_sign(seed: bytes, pk: bytes, msg: bytes) -> bytes:
    a, prefix = _ed_clamp_digest(seed)
    r = int.from_bytes(hashlib.sha512(prefix + msg).digest(), "little") % _L
    R = _ed_encode(_ed_scalarmult(_B, r))
    k = int.from_bytes(hashlib.sha512(R + pk + msg).digest(), "little") % _L
    S = (r + k * a) % _L
    return R + S.to_bytes(32, "little")


def ed25519_verify(pk: bytes, msg: bytes, sig: bytes) -> bool:
    if len(pk) != 32 or len(sig) != 64:
        return False
    A = _ed_decode(pk)
    R = _ed_decode(sig[:32])
    S = int.from_bytes(sig[32:], "little")
    if A is None or R is None or S >= _L:
        return False
    k = int.from_bytes(hashlib.sha512(sig[:32] + pk + msg).digest(), "little") % _L
    lhs = _ed_scalarmult(_B, S)
    rhs = _ed_add(R, _ed_scalarmult(A, k))
    return _ed_encode(lhs) == _ed_encode(rhs)
