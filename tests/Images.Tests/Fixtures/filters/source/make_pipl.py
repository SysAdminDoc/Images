"""Writes pipl.bin, the PiPL resource that names the test filter and its entry point."""
import struct
import sys
from pathlib import Path

PHOTOSHOP = 0x3842494D  # '8BIM'


def prop(key, data):
    padded = data + b'\0' * (-len(data) % 4)
    return struct.pack('<IIii', PHOTOSHOP, key, 0, len(data)) + padded


def pascal(text):
    raw = text.encode('ascii')
    return bytes([len(raw)]) + raw


props = [
    prop(0x6B696E64, struct.pack('<I', 0x3842464D)),        # kind = '8BFM' (filter)
    prop(0x38363634, b'PluginMain\0'),                       # '8664' = x64 entry point
    prop(0x76657273, struct.pack('<i', 4 << 16)),            # vers = filter interface 4.0
    prop(0x6D6F6465, struct.pack('<H', 0x10 | 0x40)),        # mode = RGB and grayscale
    prop(0x63617467, pascal('Images test')),                 # catg
    prop(0x6E616D65, pascal('Invert (Images test)')),        # name
    prop(0x6E61626F, b''),                                   # nabo = no About box
]
data = struct.pack('<hii', 1, 0, len(props)) + b''.join(props)
out = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).with_name('pipl.bin')
out.write_bytes(data)
print(f'{out}: {len(data)} bytes')
