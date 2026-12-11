"""Pure-Python PlayFair decryption and /fp-setup handler.

Ported from TwinDesk/UxPlay (playfair/*.c, fairplay.js, fp-replies.js).
"""
import base64
import math
import struct

from playfair_tables import (
    MESSAGE_IV,
    MESSAGE_KEY,
    TABLE_S1,
    TABLE_S2,
    TABLE_S3,
    TABLE_S4,
    TABLE_S5,
    TABLE_S6,
    TABLE_S7,
    TABLE_S8,
    TABLE_S9,
    TABLE_S10,
    T_KEY,
    X_KEY,
    Z_KEY,
)

FP_HEADER = bytes([0x46, 0x50, 0x4C, 0x59, 0x03, 0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x14])

REPLIES = tuple(
    base64.b64decode(s)
    for s in (
        "RlBMWQMBAgAAAACCAgAPnz+eCiUh298xKrK/sp6NIytjdqjIGHAdIq6T2Cc3/q+dtP30HC26nR9Jyqq/ZZGsH3vG9+BmPSGv4BVllT6rgfQYzu0JWtt8PQ4lSQmnmDHUnDmClzQ0+stCxjoc2RGm/pQaim1KdDtGw6dknkTHiVXknYFVAJVJxOL3o/bVug==",
        "RlBMWQMBAgAAAACCAgHPMqJXFLJST4qgrXrxZON7z0Qk4gAEfvwK1nr82V3tHCcwu1kbli7WOpxN7Yi6j8eN5k2RzP1ce1baiOMfXM6vx0MZlaAWZaVOGTnSW5TbZLnkXY0GPh5q8H6WVhYrDvpAQnXqWkTZWRxyVrn75lE4mLgCJ3IZiFcWUJQq2UZoig==",
        "RlBMWQMBAgAAAACCAgLBaaNS7u01sYzdnFjWTxbBUZqJ61MXvQ1DNs1o9jj/nQFqW1K3+pIWsrZUgseERBGBIaLH/tg9txGekYKq19GMcGPipFdVWRCvng78djR9FkBDgH9YHuT75Cyp3twbXrKjqj0uzVnn7ucLNinyKv0WHYdzU925mtyOBwBuVvhQzg==",
        "RlBMWQMBAgAAAACCAgOQAeFyfg9X+fWIDbEEpiV6I/XP/xq74ekwRSUa+5frn8ABHr4POoHfW2kddqyy96XHCOPTKPVrs5295fKcihf0gUh+OuhjxngyVCLm944WbRiqf9Y2JYvOKHJvZh9ziJPORDEeS+bAU1GT5e9y6GhiM3KcIn2CDJmURdiSRsjDWQ==",
    )
)

_SAP_IV = bytes([
    0x2B, 0x84, 0xFB, 0x79, 0xDA, 0x75, 0xB9, 0x04, 0x6C, 0x24, 0x73, 0xF7, 0xD1, 0xC4, 0xAB, 0x0E,
])
_SAP_KEY_MATERIAL = bytes([
    0xA1, 0x1A, 0x4A, 0x83, 0xF2, 0x7A, 0x75, 0xEE, 0xA2, 0x1A, 0x7D, 0xB8, 0x8D, 0x77, 0x92, 0xAB,
])
_INDEX_MANGLE = (0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36, 0x6C)
_INITIAL_SESSION_KEY = bytes([
    0xDC, 0xDC, 0xF3, 0xB9, 0x0B, 0x74, 0xDC, 0xFB, 0x86, 0x7F, 0xF7, 0x60, 0x16, 0x72, 0x90, 0x51,
])
_STATIC_SOURCE_1 = bytes([
    0xFA, 0x9C, 0xAD, 0x4D, 0x4B, 0x68, 0x26, 0x8C, 0x7F, 0xF3, 0x88, 0x99, 0xDE, 0x92, 0x2E, 0x95, 0x1E,
])
_STATIC_SOURCE_2 = bytes([
    0xEC, 0x4E, 0x27, 0x5E, 0xFD, 0xF2, 0xE8, 0x30, 0x97, 0xAE, 0x70, 0xFB, 0xE0, 0x00, 0x3F, 0x1C,
    0x39, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x09, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
])
_DEFAULT_SAP = bytes([
    0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79,
    0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79,
    0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x00, 0x00, 0x00, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79,
    0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79,
    0x79, 0x79, 0x79, 0x79, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02, 0x03, 0x02, 0x53,
    0x00, 0x01, 0xCC, 0x34, 0x2A, 0x5E, 0x5B, 0x1A, 0x67, 0x73, 0xC2, 0x0E, 0x21, 0xB8, 0x22, 0x4D,
    0xF8, 0x62, 0x48, 0x18, 0x64, 0xEF, 0x81, 0x0A, 0xAE, 0x2E, 0x37, 0x03, 0xC8, 0x81, 0x9C, 0x23,
    0x53, 0x9D, 0xE5, 0xF5, 0xD7, 0x49, 0xBC, 0x5B, 0x7A, 0x26, 0x6C, 0x49, 0x62, 0x83, 0xCE, 0x7F,
    0x03, 0x93, 0x7A, 0xE1, 0xF6, 0x16, 0xDE, 0x0C, 0x15, 0xFF, 0x33, 0x8C, 0xCA, 0xFF, 0xB0, 0x9E,
    0xAA, 0xBB, 0xE4, 0x0F, 0x5D, 0x5F, 0x55, 0x8F, 0xB9, 0x7F, 0x17, 0x31, 0xF8, 0xF7, 0xDA, 0x60,
    0xA0, 0xEC, 0x65, 0x79, 0xC3, 0x3E, 0xA9, 0x83, 0x12, 0xC3, 0xB6, 0x71, 0x35, 0xA6, 0x69, 0x4F,
    0xF8, 0x23, 0x05, 0xD9, 0xBA, 0x5C, 0x61, 0x5F, 0xA2, 0x54, 0xD2, 0xB1, 0x83, 0x45, 0x83, 0xCE,
    0xE4, 0x2D, 0x44, 0x26, 0xC8, 0x35, 0xA7, 0xA5, 0xF6, 0xC8, 0x42, 0x1C, 0x0D, 0xA3, 0xF1, 0xC7,
    0x00, 0x50, 0xF2, 0xE5, 0x17, 0xF8, 0xD0, 0xFA, 0x77, 0x8D, 0xFB, 0x82, 0x8D, 0x40, 0xC7, 0x8E,
    0x94, 0x1E, 0x1E, 0x1E,
])

_MD5_SHIFT = (
    7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
    5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
    4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
    6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
)
_MD5_K = tuple(int((1 << 32) * abs(math.sin(i + 1))) & 0xFFFFFFFF for i in range(64))


def _rol32(x: int, count: int) -> int:
    x &= 0xFFFFFFFF
    return ((x << count) | (x >> (32 - count))) & 0xFFFFFFFF


def _rol8(x: int, count: int) -> int:
    x &= 0xFF
    return ((x << count) | (x >> (8 - count))) & 0xFF


def _rol8x(x: int, count: int) -> int:
    x &= 0xFF
    return (x << count) | (x >> (8 - count))


def _weird_ror8(x: int, count: int) -> int:
    if count == 0:
        return 0
    x &= 0xFF
    return (x >> count) | (x << (8 - count))


def _weird_rol8(x: int, count: int) -> int:
    if count == 0:
        return 0
    x &= 0xFF
    return ((x << count) & 0xFF) | (x >> (8 - count))


def _weird_rol32(x: int, count: int) -> int:
    if count == 0:
        return 0
    x &= 0xFF
    return ((x << count) ^ (x >> (8 - count))) & 0xFFFFFFFF


def _modified_md5(original_block_in: bytes, key_in: bytes) -> bytes:
    block_in = bytearray(original_block_in[:64])
    key_words = list(struct.unpack("<4I", key_in[:16]))
    A, B, C, D = key_words
    for i in range(64):
        if i < 16:
            j = i
            f_val = (B & C) | ((~B) & D)
        elif i < 32:
            j = (5 * i + 1) % 16
            f_val = (B & D) | (C & (~D))
        elif i < 48:
            j = (3 * i + 5) % 16
            f_val = B ^ C ^ D
        else:
            j = (7 * i) % 16
            f_val = C ^ (B | (~D))
        inp = (block_in[4 * j] << 24) | (block_in[4 * j + 1] << 16) | (block_in[4 * j + 2] << 8) | block_in[4 * j + 3]
        z = (A + inp + _MD5_K[i] + (f_val & 0xFFFFFFFF)) & 0xFFFFFFFF
        z = _rol32(z, _MD5_SHIFT[i])
        z = (z + B) & 0xFFFFFFFF
        tmp = D
        D = C
        C = B
        B = z
        A = tmp
        if i == 31:
            bw = list(struct.unpack("<16I", block_in))
            for idx1, idx2 in (
                (A & 15, B & 15),
                (C & 15, D & 15),
                ((A >> 4) & 15, (B >> 4) & 15),
                ((A >> 8) & 15, (B >> 8) & 15),
                ((A >> 12) & 15, (B >> 12) & 15),
            ):
                bw[idx1], bw[idx2] = bw[idx2], bw[idx1]
            block_in = bytearray(struct.pack("<16I", *bw))

    return struct.pack(
        "<4I",
        (key_words[0] + A) & 0xFFFFFFFF,
        (key_words[1] + B) & 0xFFFFFFFF,
        (key_words[2] + C) & 0xFFFFFFFF,
        (key_words[3] + D) & 0xFFFFFFFF,
    )


def _garble(buffer0: bytearray, buffer1: bytearray, buffer2: bytearray, buffer3: bytearray, buffer4: bytearray) -> None:
    buffer2[12] = (0x14 + (((buffer1[64] & 92) | ((buffer1[99] // 3) & 35)) & buffer4[_rol8x(buffer4[buffer1[206] % 21], 4) % 21])) & 0xFF
    buffer1[4] = ((buffer1[99] // 5) * (buffer1[99] // 5) * 2) & 0xFF
    buffer2[34] = 0xB8
    buffer1[153] ^= (buffer2[buffer1[203] % 35] * buffer2[buffer1[203] % 35] * buffer1[190]) & 0xFF
    buffer0[3] = (buffer0[3] - (((buffer4[buffer1[205] % 21] >> 1) & 80) | 0xE6440)) & 0xFF
    buffer0[16] = 0x93
    buffer0[13] = 0x62
    buffer1[33] = (buffer1[33] - (buffer4[buffer1[36] % 21] & 0xF6)) & 0xFF
    tmp2 = buffer2[buffer1[67] % 35]
    buffer2[12] = 0x07
    tmp = buffer0[buffer1[181] % 20]
    buffer1[2] = (buffer1[2] - 3136) & 0xFF
    buffer0[19] = buffer4[buffer1[58] % 21]
    buffer3[0] = (92 - buffer2[buffer1[32] % 35]) & 0xFF
    buffer3[4] = (buffer2[buffer1[15] % 35] + 0x9E) & 0xFF
    buffer1[34] = (buffer1[34] + (buffer4[((buffer2[buffer1[15] % 35] + 0x9E) & 0xFF) % 21] // 5)) & 0xFF
    buffer0[19] = (buffer0[19] + 0xFFFFFEE6 - ((buffer0[buffer3[4] % 20] >> 1) & 102)) & 0xFF
    buffer1[15] = ((3 * (((buffer1[72] >> (buffer4[buffer1[190] % 21] & 7)) ^ (buffer1[72] << ((7 - (buffer4[buffer1[190] % 21] - 1) & 7)))) - (3 * buffer4[buffer1[126] % 21]))) ^ buffer1[15]) & 0xFF
    buffer0[15] ^= (buffer2[buffer1[181] % 35] ** 3) & 0xFF
    buffer2[4] ^= (buffer1[202] // 3) & 0xFF
    A = (92 - buffer0[buffer3[0] % 20]) & 0xFFFFFFFF
    E = (A & 0xC6) | ((~buffer1[105] & 0xFFFFFFFF) & 0xC6) | (A & (~buffer1[105] & 0xFFFFFFFF))
    buffer2[1] = (buffer2[1] + (E * E * E)) & 0xFF
    buffer0[19] ^= (((224 | (buffer4[buffer1[92] % 21] & 27)) * buffer2[buffer1[41] % 35]) // 3) & 0xFF
    buffer1[140] = (buffer1[140] + _weird_ror8(92, buffer1[5] & 7)) & 0xFF
    nb4 = (~buffer1[4]) & 0xFFFFFFFF
    buffer2[12] = (buffer2[12] + ((((nb4 ^ buffer2[buffer1[12] % 35]) | buffer1[182]) & 192) | ((nb4 ^ buffer2[buffer1[12] % 35]) & buffer1[182]))) & 0xFF
    buffer1[36] = (buffer1[36] + 125) & 0xFF
    buffer1[124] = _rol8x((((74 & buffer1[138]) | ((74 | buffer1[138]) & buffer0[15])) & buffer0[buffer1[43] % 20]) | (((74 & buffer1[138]) | ((74 | buffer1[138]) & buffer0[15]) | buffer0[buffer1[43] % 20]) & 95), 4) & 0xFF
    buffer3[8] = (((buffer0[buffer3[4] % 20] & 95) & ((buffer4[buffer1[68] % 21] & 46) << 1)) | 16) ^ 92
    A = buffer1[177] + buffer4[buffer1[79] % 21]
    D = (((A >> 1) | ((3 * buffer1[148]) // 5)) & buffer2[1]) | ((A >> 1) & ((3 * buffer1[148]) // 5))
    buffer3[12] = (-34 - D) & 0xFF
    A = (8 - (buffer2[22] & 7)) & 0xFFFFFFFF
    B = buffer1[33] >> (A & 7)
    C = (buffer1[33] << (buffer2[22] & 7)) & 0xFFFFFFFF
    buffer2[16] = (buffer2[16] + ((buffer2[buffer3[0] % 35] & 159) | buffer0[buffer3[4] % 20] | 8) - ((B ^ C) | 128)) & 0xFF
    buffer0[14] ^= buffer2[buffer3[12] % 35]
    A = _weird_rol8(buffer4[buffer0[buffer1[201] % 20] % 21], (buffer2[buffer1[112] % 35] << 1) & 7)
    D = (buffer0[buffer1[208] % 20] & 131) | (buffer0[buffer1[164] % 20] & 124)
    buffer1[19] = (buffer1[19] + ((A & (D // 5)) | ((A | (D // 5)) & 37))) & 0xFF
    buffer2[8] = _weird_ror8(140, ((buffer4[buffer1[45] % 21] + 92) ** 2) & 7) & 0xFF
    buffer1[190] = 56
    buffer2[8] ^= buffer3[0]
    buffer1[53] = (~((buffer0[buffer1[83] % 20] | 204) // 5)) & 0xFF
    buffer0[13] = (buffer0[13] + buffer0[buffer1[41] % 20]) & 0xFF
    buffer0[10] = (((buffer2[buffer3[0] % 35] & buffer1[2]) | ((buffer2[buffer3[0] % 35] | buffer1[2]) & buffer3[12])) // 15) & 0xFF
    A = (((56 | (buffer4[buffer1[2] % 21] & 68)) | buffer2[buffer3[8] % 35]) & 42) | (((buffer4[buffer1[2] % 21] & 68) | 56) & buffer2[buffer3[8] % 35])
    buffer3[16] = (A * A + 110) & 0xFF
    buffer3[20] = (202 - buffer3[16]) & 0xFF
    buffer3[24] = buffer1[151]
    buffer2[13] ^= buffer4[buffer3[0] % 21]
    B = ((buffer2[buffer1[179] % 35] - 38) & 177) | (buffer3[12] & 177)
    C = (buffer2[buffer1[179] % 35] - 38) & buffer3[12]
    buffer3[28] = (30 + ((B | C) * (B | C))) & 0xFF
    buffer3[32] = (buffer3[28] + 62) & 0xFF
    nb4_30 = (~buffer4[buffer3[0] % 21]) & 0xFFFFFFFF
    A = ((buffer3[20] + (buffer3[0] & 74)) | nb4_30) & 121
    B = (buffer3[20] + (buffer3[0] & 74)) & nb4_30
    tmp3 = (A | B) & 0xFFFFFFFF
    C = (((tmp3 ^ 0xFFFFFFA6) | buffer3[0]) & 4) | ((tmp3 ^ 0xFFFFFFA6) & buffer3[0])
    buffer1[47] = ((buffer2[buffer1[89] % 35] + C) ^ buffer1[47]) & 0xFF
    buffer3[36] = (((_rol8((tmp & 179) + 68, 2) & buffer0[3]) | (tmp2 & (~buffer0[3] & 0xFFFFFFFF))) - 15) & 0xFF
    buffer1[123] ^= 221
    # Note C unsigned division when numerator wraps negative -> uint32
    A = ((buffer4[buffer3[0] % 21] // 3) - buffer2[buffer3[4] % 35]) & 0xFFFFFFFF
    C = (((buffer3[0] & 163) + 92) & 246) | (buffer3[0] & 92)
    E = ((C | buffer3[24]) & 54) | (C & buffer3[24])
    buffer3[40] = (A - E) & 0xFF
    buffer3[44] = (tmp3 ^ 81 ^ (((buffer3[0] >> 1) & 101) + 26)) & 0xFF
    buffer3[48] = buffer2[buffer3[4] % 35] & 27
    buffer3[52] = 27
    buffer3[56] = 199
    v_b4 = buffer4[buffer3[0] % 21]
    buffer3[64] = (
        buffer3[4] + (
            (
                (
                    (((buffer3[40] | buffer3[24]) & 177) | (buffer3[40] & buffer3[24])) &
                    (((buffer4[buffer3[0] % 20] & 177) | 176) | (v_b4 & (~3 & 0xFFFFFFFF)))
                ) | (
                    (((buffer3[40] & buffer3[24]) | ((buffer3[40] | buffer3[24]) & 177)) & 199) |
                    ((((v_b4 & 1) + 176) | (v_b4 & (~3 & 0xFFFFFFFF))) & buffer3[56])
                )
            ) & (~buffer3[52] & 0xFFFFFFFF) | buffer3[48]
        )
    ) & 0xFF
    buffer2[33] ^= buffer1[26]
    buffer1[106] ^= buffer3[20] ^ 133
    buffer2[30] = ((((buffer3[64] // 3) - (275 | (buffer3[0] & 247))) & 0xFFFFFFFF) ^ buffer0[buffer1[122] % 20]) & 0xFF
    buffer1[22] = (buffer2[buffer1[90] % 35] & 95) | 68
    A = (buffer4[buffer3[36] % 21] & 184) | (buffer2[buffer3[44] % 35] & (~184 & 0xFFFFFFFF))
    buffer2[18] = (buffer2[18] + ((A * A * A) >> 1)) & 0xFF
    buffer2[5] = (buffer2[5] - buffer4[buffer1[92] % 21]) & 0xFF
    A = (((buffer1[41] & (~24 & 0xFFFFFFFF)) | (buffer2[buffer1[183] % 35] & 24)) & (buffer3[16] + 53)) | (buffer3[20] & buffer2[buffer3[20] % 35])
    B = (buffer1[17] & (~buffer3[44] & 0xFFFFFFFF)) | (buffer0[buffer1[59] % 20] & buffer3[44])
    buffer2[18] ^= (A * B) & 0xFF
    A = _weird_ror8(buffer1[11], buffer2[buffer1[28] % 35] & 7) & 7
    B = (((buffer0[buffer1[93] % 20] & (~buffer0[14] & 0xFFFFFFFF)) | (buffer0[14] & 150)) & (~28 & 0xFFFFFFFF)) | (buffer1[7] & 28)
    w_r8 = _weird_rol8(buffer2[buffer3[0] % 35], A)
    buffer2[22] = ((((B | w_r8) & buffer2[33]) | (B & w_r8)) + 74) & 0xFF
    A = buffer4[(buffer0[buffer1[39] % 20] ^ 217) % 21]
    b0_15_sub = (
        ((((buffer3[20] | buffer3[0]) & 214) | (buffer3[20] & buffer3[0])) & A) |
        (((((buffer3[20] | buffer3[0]) & 214) | (buffer3[20] & buffer3[0]) | A)) & buffer3[32])
    )
    buffer0[15] = (buffer0[15] - b0_15_sub) & 0xFF
    B = ((buffer2[buffer1[57] % 35] & buffer0[buffer3[64] % 20]) | ((buffer0[buffer3[64] % 20] | buffer2[buffer1[57] % 35]) & 95) | (buffer3[64] & 45) | 82) & 32
    C = ((buffer2[buffer1[57] % 35] & buffer0[buffer3[64] % 20]) | ((buffer2[buffer1[57] % 35] | buffer0[buffer3[64] % 20]) & 95)) & ((buffer3[64] & 45) | 82)
    D = (((buffer3[0] // 3) - (buffer3[64] | buffer1[22])) ^ (buffer3[28] + 62) ^ (B | C)) & 0xFFFFFFFF
    T = buffer0[(D & 0xFF) % 20]
    buffer3[68] = ((buffer0[buffer1[99] % 20] ** 4) | buffer2[buffer3[64] % 35]) & 0xFF
    U = buffer0[buffer1[50] % 20]
    W = buffer2[buffer1[138] % 35]
    X = buffer4[buffer1[39] % 21]
    Y = buffer0[buffer1[4] % 20]
    Z = buffer4[buffer1[202] % 21]
    V = buffer0[buffer1[151] % 20]
    S = buffer2[buffer1[14] % 35]
    R = buffer0[buffer1[145] % 20]
    A = (buffer2[buffer3[68] % 35] & buffer0[buffer1[209] % 20]) | ((buffer2[buffer3[68] % 35] | buffer0[buffer1[209] % 20]) & 24)
    B = _weird_rol8(buffer4[buffer1[127] % 21], buffer2[buffer3[68] % 35] & 7)
    C = (A & buffer0[10]) | (B & (~buffer0[10] & 0xFFFFFFFF))
    D = 7 ^ (buffer4[buffer2[buffer3[36] % 35] % 21] << 1)
    buffer3[72] = ((C & 71) | (D & (~71 & 0xFFFFFFFF))) & 0xFF
    buffer2[2] = (buffer2[2] + ((((buffer0[buffer3[20] % 20] << 1) & 159) | (buffer4[buffer1[190] % 21] & (~159 & 0xFFFFFFFF))) & ((((buffer4[buffer3[64] % 21] & 110) | (buffer0[buffer1[25] % 20] & (~110 & 0xFFFFFFFF))) & (~150 & 0xFFFFFFFF)) | (buffer1[25] & 150)))) & 0xFF
    buffer2[14] = (buffer2[14] - (((buffer2[buffer3[20] % 35] & (buffer3[72] ^ buffer2[buffer1[100] % 35])) & (~34 & 0xFFFFFFFF)) | (buffer1[97] & 34))) & 0xFF
    buffer0[17] = 115
    t_b4_b0 = buffer4[buffer1[17] % 21] | buffer0[buffer3[20] % 20]
    t_b4_a_b0 = buffer4[buffer1[17] % 21] & buffer0[buffer3[20] % 20]
    buffer1[23] ^= (((((t_b4_b0 & buffer3[72]) | t_b4_a_b0) & (buffer1[50] // 3)) | (((t_b4_b0 & buffer3[72]) | t_b4_a_b0 | (buffer1[50] // 3)) & 246)) << 1) & 0xFF
    buffer0[13] = ((((((buffer0[buffer3[40] % 20] | buffer1[10]) & 82) | (buffer0[buffer3[40] % 20] & buffer1[10])) & 209) | ((buffer0[buffer1[39] % 20] << 1) & 46)) >> 1) & 0xFF
    buffer2[33] = (buffer2[33] - (buffer1[113] & 9)) & 0xFF
    buffer2[28] = (buffer2[28] - ((((2 | (buffer1[110] & 222)) >> 1) & (~223 & 0xFFFFFFFF)) | (buffer3[20] & 223))) & 0xFF
    J = _weird_rol8(V | Z, U & 7)
    A = (buffer2[16] & T) | (W & (~buffer2[16] & 0xFFFFFFFF))
    B = (buffer1[33] & 17) | (X & (~17 & 0xFFFFFFFF))
    ab5 = (A + B) // 5
    E = ((Y | ab5) & 147) | (Y & ab5)
    b38_je = (buffer3[8] + J + E) & 0xFF
    M = (buffer3[40] & buffer4[b38_je % 21]) | ((buffer3[40] | buffer4[b38_je % 21]) & buffer2[23])
    nb1_184 = (~buffer1[184]) & 0xFFFFFFFF
    b4_b320 = (buffer4[buffer3[20] % 21] - 48) & 0xFFFFFFFF
    buffer0[15] = (((b4_b320 & nb1_184) | (b4_b320 & 189) | (189 & nb1_184)) & (M * M * M)) & 0xFF
    buffer2[22] = (buffer2[22] + buffer1[183]) & 0xFF
    buffer3[76] = ((3 * buffer4[buffer1[1] % 21]) ^ buffer3[0]) & 0xFF
    A = buffer2[b38_je % 35]
    F = ((((buffer4[buffer1[178] % 21] & A) | ((buffer4[buffer1[178] % 21] | A) & 209)) * buffer0[buffer1[13] % 20]) * (buffer4[buffer1[26] % 21] >> 1)) & 0xFFFFFFFF
    G = (((F + 0x733FFFF9) * 198 - ((((F + 0x733FFFF9) * 396 + 212) & 0xFFFFFFFF) & 212)) + 85) & 0xFFFFFFFF
    buffer3[80] = (buffer3[36] + (G ^ 148) + ((G ^ 107) << 1) - 127) & 0xFF
    buffer3[84] = (buffer2[buffer3[64] % 35] & 245) | (buffer2[buffer3[20] % 35] & 10)
    A = buffer0[buffer3[68] % 20] | 81
    buffer2[18] = (buffer2[18] - (((A * A * A) & (~buffer0[15] & 0xFFFFFFFF)) | ((buffer3[80] // 15) & buffer0[15]))) & 0xFF
    buffer3[88] = (buffer3[8] + J + E - buffer0[buffer1[160] % 20] + (buffer4[buffer0[b38_je % 20] % 21] // 3)) & 0xFF
    B = (((R ^ buffer3[72]) & (~198 & 0xFFFFFFFF)) | ((S * S) & 198)) & 0xFFFFFFFF
    F = (buffer4[buffer1[69] % 21] & buffer1[172]) | ((buffer4[buffer1[69] % 21] | buffer1[172]) & ((buffer3[12] - B + 77) & 0xFFFFFFFF))
    buffer0[16] = (147 - ((buffer3[72] & ((F & 251) | 1)) | (((F & 250) | buffer3[72]) & 198))) & 0xFF
    C = (buffer4[buffer1[168] % 21] & buffer0[buffer1[29] % 20] & 7) | ((buffer4[buffer1[168] % 21] | buffer0[buffer1[29] % 20]) & 6)
    F = (buffer4[buffer1[155] % 21] & buffer1[105]) | ((buffer4[buffer1[155] % 21] | buffer1[105]) & 141)
    buffer0[3] = (buffer0[3] - buffer4[_weird_rol32(F, C) % 21]) & 0xFF
    buffer1[5] = (_weird_ror8(buffer0[12], (buffer0[buffer1[61] % 20] // 5) & 7) ^ (((~buffer2[buffer3[84] % 35]) & 0xFFFFFFFF) // 5)) & 0xFF
    buffer1[198] = (buffer1[198] + buffer1[3]) & 0xFF
    A = 162 | buffer2[buffer3[64] % 35]
    buffer1[164] = (buffer1[164] + ((A * A) // 5)) & 0xFF
    G = _weird_ror8(139, buffer3[80] & 7)
    C = ((buffer4[buffer3[64] % 21] ** 3) & 95) | (buffer0[buffer3[40] % 20] & (~95 & 0xFFFFFFFF))
    buffer3[92] = ((G & 12) | (buffer0[buffer3[20] % 20] & 12) | (G & buffer0[buffer3[20] % 20]) | C) & 0xFF
    buffer2[12] = (buffer2[12] + (((buffer1[103] & 32) | (buffer3[92] & (buffer1[103] | 60)) | 16) // 3)) & 0xFF
    buffer3[96] = buffer1[143]
    buffer3[100] = 27
    t_40_35 = (buffer3[40] & (~buffer2[8] & 0xFFFFFFFF)) | (buffer1[35] & buffer2[8])
    buffer3[104] = ((t_40_35 & buffer3[64]) ^ 119) & 0xFF
    buffer3[108] = (238 & ((t_40_35 & buffer3[64]) << 1)) & 0xFF
    nb3_64 = (~buffer3[64]) & 0xFFFFFFFF
    buffer3[112] = ((nb3_64 & (buffer3[84] // 3)) ^ 49) & 0xFF
    buffer3[116] = (98 & ((nb3_64 & (buffer3[84] // 3)) << 1)) & 0xFF
    A = (buffer1[35] & buffer2[8]) | (buffer3[40] & (~buffer2[8] & 0xFFFFFFFF))
    B = (A & buffer3[64]) | ((buffer3[84] // 3) & nb3_64)
    buffer1[143] = (buffer3[96] - ((B & (86 + ((buffer1[172] & 64) >> 1))) | (((((buffer1[172] & 65) >> 1) ^ 86) | ((nb3_64 & (buffer3[84] // 3)) | (t_40_35 & buffer3[64]))) & buffer3[100]))) & 0xFF
    buffer2[29] = 162
    A = (((buffer4[buffer3[88] % 21] & 160) | (buffer0[buffer1[125] % 20] & 95)) >> 1)
    B = buffer2[buffer1[149] % 35] ^ ((buffer1[43] * buffer1[43]) & 0xFFFFFFFF)
    buffer0[15] = (buffer0[15] + ((B & A) | ((A | B) & 115))) & 0xFF
    buffer3[120] = (buffer3[64] - buffer0[buffer3[40] % 20]) & 0xFF
    buffer1[95] = buffer4[buffer3[20] % 21]
    A = _weird_ror8(buffer2[buffer3[80] % 35], (buffer2[buffer1[17] % 35] ** 3) & 7)
    buffer0[7] = (buffer0[7] - (A * A)) & 0xFF
    buffer2[8] = (buffer2[8] - buffer1[184] + (buffer4[buffer1[202] % 21] ** 3)) & 0xFF
    buffer0[16] = (buffer2[buffer1[102] % 35] << 1) & 132
    buffer3[124] = ((buffer4[buffer3[40] % 21] >> 1) ^ buffer3[68]) & 0xFF
    buffer0[7] = (buffer0[7] - (buffer0[buffer1[191] % 20] - (((buffer4[buffer1[80] % 21] << 1) & (~177 & 0xFFFFFFFF)) | (buffer4[buffer4[buffer3[88] % 21] % 21] & 177)))) & 0xFF
    buffer0[6] = buffer0[buffer1[119] % 20]
    A = (buffer4[buffer1[190] % 21] & (~209 & 0xFFFFFFFF)) | (buffer1[118] & 209)
    B = (buffer0[buffer3[120] % 20] * buffer0[buffer3[120] % 20]) & 0xFFFFFFFF
    buffer0[12] = ((buffer0[buffer3[84] % 20] ^ ((buffer2[buffer1[71] % 35] + buffer2[buffer1[15] % 35]) & 0xFFFFFFFF)) & ((A & B) | ((A | B) & 27))) & 0xFF
    B = (buffer1[32] & buffer2[buffer3[88] % 35]) | ((buffer1[32] | buffer2[buffer3[88] % 35]) & 23)
    D = (((buffer4[buffer1[57] % 21] * 231) & 169) | (B & 86)) & 0xFFFFFFFF
    F = (((buffer0[buffer1[82] % 20] & (~29 & 0xFFFFFFFF)) | (buffer4[buffer3[124] % 21] & 29)) & 190) | (buffer4[(D // 5) % 21] & (~190 & 0xFFFFFFFF))
    H = (buffer0[buffer3[40] % 20] ** 3) & 0xFFFFFFFF
    K = (H & buffer1[82]) | (H & 92) | (buffer1[82] & 92)
    buffer3[128] = (((F & K) | ((F | K) & 192)) ^ (D // 5)) & 0xFF
    buffer2[25] ^= (((buffer0[buffer3[120] % 20] << 1) * buffer1[5]) - (_weird_rol8(buffer3[76], buffer4[buffer3[124] % 21] & 7) & (buffer3[20] + 110))) & 0xFF


def _sap_hash(block_in: bytes) -> bytes:
    block_words = struct.unpack("<16I", block_in[:64])
    buffer0 = bytearray([0x96, 0x5F, 0xC6, 0x53, 0xF8, 0x46, 0xCC, 0x18, 0xDF, 0xBE, 0xB2, 0xF8, 0x38, 0xD7, 0xEC, 0x22, 0x03, 0xD1, 0x20, 0x8F])
    buffer1 = bytearray(210)
    buffer2 = bytearray([0x43, 0x54, 0x62, 0x7A, 0x18, 0xC3, 0xD6, 0xB3, 0x9A, 0x56, 0xF6, 0x1C, 0x14, 0x3F, 0x0C, 0x1D, 0x3B, 0x36, 0x83, 0xB1, 0x39, 0x51, 0x4A, 0xAA, 0x09, 0x3E, 0xFE, 0x44, 0xAF, 0xDE, 0xC3, 0x20, 0x9D, 0x42, 0x3A])
    buffer3 = bytearray(132)
    buffer4 = bytearray([0xED, 0x25, 0xD1, 0xBB, 0xBC, 0x27, 0x9F, 0x02, 0xA2, 0xA9, 0x11, 0x00, 0x0C, 0xB3, 0x52, 0xC0, 0xBD, 0xE3, 0x1B, 0x49, 0xC7])
    i0_index = (18, 22, 23, 0, 5, 19, 32, 31, 10, 21, 30)

    for i in range(210):
        in_word = block_words[(i % 64) >> 2]
        buffer1[i] = (in_word >> ((3 - (i % 4)) << 3)) & 0xFF

    for i in range(840):
        x = buffer1[((i - 155) & 0xFFFFFFFF) % 210]
        y = buffer1[((i - 57) & 0xFFFFFFFF) % 210]
        z = buffer1[((i - 13) & 0xFFFFFFFF) % 210]
        w = buffer1[i % 210]
        buffer1[i % 210] = (_rol8(y, 5) + (_rol8(z, 3) ^ w) - _rol8(x, 7)) & 0xFF

    _garble(buffer0, buffer1, buffer2, buffer3, buffer4)

    key_out = bytearray([0xE1] * 16)
    for i in range(11):
        if i == 3:
            key_out[i] = 0x3D
        else:
            key_out[i] = (key_out[i] + buffer3[i0_index[i] * 4]) & 0xFF
    for i in range(20):
        key_out[i % 16] ^= buffer0[i]
    for i in range(35):
        key_out[i % 16] ^= buffer2[i]
    for i in range(210):
        key_out[i % 16] ^= buffer1[i]

    for _ in range(16):
        for i in range(16):
            x = key_out[((i - 7) & 0xFFFFFFFF) % 16]
            y = key_out[i]
            z = key_out[((i - 37) & 0xFFFFFFFF) % 16]
            w = key_out[((i - 177) & 0xFFFFFFFF) % 16]
            key_out[i] = _rol8(x, 1) ^ y ^ _rol8(z, 6) ^ _rol8(w, 5)
    return bytes(key_out)


def _table_s1(i: int) -> int:
    return ((31 * i) % 0x28) << 8


def _table_s2(i: int) -> int:
    return ((97 * i) % 144) << 8


def _table_s4(i: int) -> int:
    return ((71 * i) % 144) << 8


def _generate_key_schedule(key_material: bytes) -> list[list[int]]:
    ks = [[0, 0, 0, 0] for _ in range(11)]
    buf = bytearray(a ^ b for a, b in zip(key_material[:16], T_KEY))
    ti = 0
    for r in range(11):
        kd = list(struct.unpack("<4I", buf))
        ks[r][0] = kd[0]
        o1, o2, o3, o4 = _table_s1(ti), _table_s1(ti + 1), _table_s1(ti + 2), _table_s1(ti + 3)
        ti += 4
        buf[0] ^= TABLE_S1[o1 + buf[0x0D]] ^ _INDEX_MANGLE[r]
        buf[1] ^= TABLE_S1[o2 + buf[0x0E]]
        buf[2] ^= TABLE_S1[o3 + buf[0x0F]]
        buf[3] ^= TABLE_S1[o4 + buf[0x0C]]
        kd = list(struct.unpack("<4I", buf))
        ks[r][1] = kd[1]
        kd[1] ^= kd[0]
        ks[r][2] = kd[2]
        kd[2] ^= kd[1]
        ks[r][3] = kd[3]
        kd[3] ^= kd[2]
        buf = bytearray(struct.pack("<4I", *kd))
    return ks


def _permute_block_1(b: bytearray) -> None:
    b[0] = TABLE_S3[b[0]]
    b[4] = TABLE_S3[0x400 + b[4]]
    b[8] = TABLE_S3[0x800 + b[8]]
    b[12] = TABLE_S3[0xC00 + b[12]]
    tmp = b[13]
    b[13] = TABLE_S3[0x100 + b[9]]
    b[9] = TABLE_S3[0xD00 + b[5]]
    b[5] = TABLE_S3[0x900 + b[1]]
    b[1] = TABLE_S3[0x500 + tmp]
    tmp = b[2]
    b[2] = TABLE_S3[0xA00 + b[10]]
    b[10] = TABLE_S3[0x200 + tmp]
    tmp = b[6]
    b[6] = TABLE_S3[0xE00 + b[14]]
    b[14] = TABLE_S3[0x600 + tmp]
    tmp = b[3]
    b[3] = TABLE_S3[0xF00 + b[7]]
    b[7] = TABLE_S3[0x300 + b[11]]
    b[11] = TABLE_S3[0x700 + b[15]]
    b[15] = TABLE_S3[0xB00 + tmp]


def _permute_block_2(b: bytearray, rnd: int) -> None:
    r = rnd * 16
    b[0] = TABLE_S4[_table_s4(r + 0) + b[0]]
    b[4] = TABLE_S4[_table_s4(r + 4) + b[4]]
    b[8] = TABLE_S4[_table_s4(r + 8) + b[8]]
    b[12] = TABLE_S4[_table_s4(r + 12) + b[12]]
    tmp = b[13]
    b[13] = TABLE_S4[_table_s4(r + 13) + b[9]]
    b[9] = TABLE_S4[_table_s4(r + 9) + b[5]]
    b[5] = TABLE_S4[_table_s4(r + 5) + b[1]]
    b[1] = TABLE_S4[_table_s4(r + 1) + tmp]
    tmp = b[2]
    b[2] = TABLE_S4[_table_s4(r + 2) + b[10]]
    b[10] = TABLE_S4[_table_s4(r + 10) + tmp]
    tmp = b[6]
    b[6] = TABLE_S4[_table_s4(r + 6) + b[14]]
    b[14] = TABLE_S4[_table_s4(r + 14) + tmp]
    tmp = b[3]
    b[3] = TABLE_S4[_table_s4(r + 3) + b[7]]
    b[7] = TABLE_S4[_table_s4(r + 7) + b[11]]
    b[11] = TABLE_S4[_table_s4(r + 11) + b[15]]
    b[15] = TABLE_S4[_table_s4(r + 15) + tmp]


def _cycle(block: bytearray, ks: list[list[int]]) -> None:
    bw = list(struct.unpack("<4I", block))
    for i in range(4):
        bw[i] ^= ks[10][i]
    block[:] = struct.pack("<4I", *bw)
    _permute_block_1(block)
    for rnd in range(9):
        k = ks[9 - rnd]
        k0 = struct.pack("<I", k[0])
        k1 = struct.pack("<I", k[1])
        k2 = struct.pack("<I", k[2])
        k3 = struct.pack("<I", k[3])
        w0 = TABLE_S5[block[3] ^ k0[3]] ^ TABLE_S6[block[2] ^ k0[2]] ^ TABLE_S8[block[0] ^ k0[0]] ^ TABLE_S7[block[1] ^ k0[1]]
        block[0:4] = struct.pack("<I", w0)
        w1 = TABLE_S5[block[7] ^ k1[3]] ^ TABLE_S6[block[6] ^ k1[2]] ^ TABLE_S7[block[5] ^ k1[1]] ^ TABLE_S8[block[4] ^ k1[0]]
        w2 = TABLE_S5[block[11] ^ k2[3]] ^ TABLE_S6[block[10] ^ k2[2]] ^ TABLE_S7[block[9] ^ k2[1]] ^ TABLE_S8[block[8] ^ k2[0]]
        w3 = TABLE_S5[block[15] ^ k3[3]] ^ TABLE_S6[block[14] ^ k3[2]] ^ TABLE_S7[block[13] ^ k3[1]] ^ TABLE_S8[block[12] ^ k3[0]]
        block[4:16] = struct.pack("<3I", w1, w2, w3)
        _permute_block_2(block, 8 - rnd)
    bw = list(struct.unpack("<4I", block))
    for i in range(4):
        bw[i] ^= ks[0][i]
    block[:] = struct.pack("<4I", *bw)


def _decrypt_message(message_in: bytes) -> bytes:
    mode = message_in[12]
    mk = MESSAGE_KEY[mode]
    miv = MESSAGE_IV[mode]
    out = bytearray(128)
    for i in range(8):
        if mode == 3:
            off = 0x80 - 0x10 * i
            buf = bytearray(message_in[off:off + 16])
        else:
            off = 0x10 * (i + 1)
            buf = bytearray(message_in[off:off + 16])
        for j in range(9):
            base = 0x80 - 0x10 * j
            buf[0x0] = TABLE_S2[_table_s2(base + 0x0) + buf[0x0]] ^ mk[base + 0x0]
            buf[0x4] = TABLE_S2[_table_s2(base + 0x4) + buf[0x4]] ^ mk[base + 0x4]
            buf[0x8] = TABLE_S2[_table_s2(base + 0x8) + buf[0x8]] ^ mk[base + 0x8]
            buf[0xC] = TABLE_S2[_table_s2(base + 0xC) + buf[0xC]] ^ mk[base + 0xC]
            tmp = buf[0x0D]
            buf[0xD] = TABLE_S2[_table_s2(base + 0xD) + buf[0x9]] ^ mk[base + 0xD]
            buf[0x9] = TABLE_S2[_table_s2(base + 0x9) + buf[0x5]] ^ mk[base + 0x9]
            buf[0x5] = TABLE_S2[_table_s2(base + 0x5) + buf[0x1]] ^ mk[base + 0x5]
            buf[0x1] = TABLE_S2[_table_s2(base + 0x1) + tmp] ^ mk[base + 0x1]
            tmp = buf[0x02]
            buf[0x2] = TABLE_S2[_table_s2(base + 0x2) + buf[0xA]] ^ mk[base + 0x2]
            buf[0xA] = TABLE_S2[_table_s2(base + 0xA) + tmp] ^ mk[base + 0xA]
            tmp = buf[0x06]
            buf[0x6] = TABLE_S2[_table_s2(base + 0x6) + buf[0xE]] ^ mk[base + 0x6]
            buf[0xE] = TABLE_S2[_table_s2(base + 0xE) + tmp] ^ mk[base + 0xE]
            tmp = buf[0x3]
            buf[0x3] = TABLE_S2[_table_s2(base + 0x3) + buf[0x7]] ^ mk[base + 0x3]
            buf[0x7] = TABLE_S2[_table_s2(base + 0x7) + buf[0xB]] ^ mk[base + 0x7]
            buf[0xB] = TABLE_S2[_table_s2(base + 0xB) + buf[0xF]] ^ mk[base + 0xB]
            buf[0xF] = TABLE_S2[_table_s2(base + 0xF) + tmp] ^ mk[base + 0xF]

            w0 = TABLE_S9[0x000 + buf[0x0]] ^ TABLE_S9[0x100 + buf[0x1]] ^ TABLE_S9[0x200 + buf[0x2]] ^ TABLE_S9[0x300 + buf[0x3]]
            w1 = TABLE_S9[0x000 + buf[0x4]] ^ TABLE_S9[0x100 + buf[0x5]] ^ TABLE_S9[0x200 + buf[0x6]] ^ TABLE_S9[0x300 + buf[0x7]]
            w2 = TABLE_S9[0x000 + buf[0x8]] ^ TABLE_S9[0x100 + buf[0x9]] ^ TABLE_S9[0x200 + buf[0xA]] ^ TABLE_S9[0x300 + buf[0xB]]
            w3 = TABLE_S9[0x000 + buf[0xC]] ^ TABLE_S9[0x100 + buf[0xD]] ^ TABLE_S9[0x200 + buf[0xE]] ^ TABLE_S9[0x300 + buf[0xF]]
            buf[:] = struct.pack("<4I", w0, w1, w2, w3)

        buf[0x0] = TABLE_S10[(0x0 << 8) + buf[0x0]]
        buf[0x4] = TABLE_S10[(0x4 << 8) + buf[0x4]]
        buf[0x8] = TABLE_S10[(0x8 << 8) + buf[0x8]]
        buf[0xC] = TABLE_S10[(0xC << 8) + buf[0xC]]
        tmp = buf[0x0D]
        buf[0xD] = TABLE_S10[(0xD << 8) + buf[0x9]]
        buf[0x9] = TABLE_S10[(0x9 << 8) + buf[0x5]]
        buf[0x5] = TABLE_S10[(0x5 << 8) + buf[0x1]]
        buf[0x1] = TABLE_S10[(0x1 << 8) + tmp]
        tmp = buf[0x02]
        buf[0x2] = TABLE_S10[(0x2 << 8) + buf[0xA]]
        buf[0xA] = TABLE_S10[(0xA << 8) + tmp]
        tmp = buf[0x06]
        buf[0x6] = TABLE_S10[(0x6 << 8) + buf[0xE]]
        buf[0xE] = TABLE_S10[(0xE << 8) + tmp]
        tmp = buf[0x3]
        buf[0x3] = TABLE_S10[(0x3 << 8) + buf[0x7]]
        buf[0x7] = TABLE_S10[(0x7 << 8) + buf[0xB]]
        buf[0xB] = TABLE_S10[(0xB << 8) + buf[0xF]]
        buf[0xF] = TABLE_S10[(0xF << 8) + tmp]

        if mode in (0, 1, 2):
            prev = message_in[0x10 * i:0x10 * i + 16] if i > 0 else miv
            dst = 0x10 * i
        else:
            prev = message_in[0x70 - 0x10 * i:0x70 - 0x10 * i + 16] if i < 7 else miv
            dst = 0x70 - 0x10 * i
        for k in range(16):
            out[dst + k] = buf[k] ^ prev[k]
    return bytes(out)


def _generate_session_key(old_sap: bytes, message_in: bytes) -> bytes:
    dec_msg = _decrypt_message(message_in)
    new_sap = _STATIC_SOURCE_1 + dec_msg + old_sap[0x80:0x100] + _STATIC_SOURCE_2
    session_key = bytearray(_INITIAL_SESSION_KEY)
    for rnd in range(5):
        base = new_sap[rnd * 64:rnd * 64 + 64]
        md5 = _modified_md5(base, bytes(session_key))
        sh = _sap_hash(base)
        sk_w = struct.unpack("<4I", sh)
        md_w = struct.unpack("<4I", md5)
        session_key = bytearray(struct.pack("<4I", *((sk_w[i] + md_w[i]) & 0xFFFFFFFF for i in range(4))))
    for i in range(0, 16, 4):
        session_key[i], session_key[i + 3] = session_key[i + 3], session_key[i]
        session_key[i + 1], session_key[i + 2] = session_key[i + 2], session_key[i + 1]
    for i in range(16):
        session_key[i] ^= 121
    return bytes(session_key)


def playfair_decrypt(message3: bytes, cipher_text: bytes) -> bytes:
    chunk1 = cipher_text[16:32]
    chunk2 = cipher_text[56:72]
    sap_key = _generate_session_key(_DEFAULT_SAP, message3)
    ks = _generate_key_schedule(sap_key)
    block = bytearray(a ^ b for a, b in zip(chunk2, Z_KEY))
    _cycle(block, ks)
    out = bytearray(block[i] ^ chunk1[i] for i in range(16))
    for i in range(16):
        out[i] ^= X_KEY[i] ^ Z_KEY[i]
    return bytes(out)


class FairPlay:
    """AirPlay FairPlay setup & ekey unwrapping."""

    def __init__(self):
        self.key_msg: bytes | None = None

    def setup(self, body: bytes) -> bytes | None:
        if not isinstance(body, (bytes, bytearray)) or len(body) < 16 or body[4] != 0x03:
            return None
        if len(body) == 16:
            mode = body[14]
            return REPLIES[mode] if mode < len(REPLIES) else None
        if len(body) == 164 and body[12] <= 3:
            self.key_msg = bytes(body)
            return FP_HEADER + bytes(body[144:164])
        return None

    def decrypt(self, ekey: bytes) -> bytes:
        if not self.key_msg:
            raise RuntimeError("FairPlay setup not done")
        if not isinstance(ekey, (bytes, bytearray)) or len(ekey) != 72:
            raise ValueError("bad ekey")
        return playfair_decrypt(self.key_msg, bytes(ekey))
