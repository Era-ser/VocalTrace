"""Rebuild the bundled CREPE tiny model offline using only Python 3.7+.

python tools/export_crepe.py vt-tiny.pth models/crepe-tiny.onnx

Source weights and architecture (torchcrepe, MIT)
https://github.com/maxrmorrison/torchcrepe/tree/19e2ec3d494c0797a5ff2a11408ec5838fba6681/torchcrepe
https://cdn.jsdelivr.net/gh/maxrmorrison/torchcrepe@19e2ec3d494c0797a5ff2a11408ec5838fba6681/torchcrepe/assets/tiny.pth
"""

import argparse
import hashlib
import io
from pathlib import Path
import pickletools
import struct
import zipfile


SHA256 = "d4993eea36ed1a0ad9ac549c740dae5265b049ce72004f00c2f59e01c0be8432"


def read_weights(path):
    # Pin this specific layout. Never unpickle or execute checkpoint contents.
    with path.open("rb") as stream:
        raw = stream.read(1962363 + 1)
    if hashlib.sha256(raw).hexdigest() != SHA256:
        raise ValueError("Expected the original torchcrepe tiny.pth (SHA256 " + SHA256 + ")")
    with zipfile.ZipFile(io.BytesIO(raw)) as archive:
        # This checkpoint stores each contiguous tensor in its own ZIP member.
        names = []
        for op, value, _ in pickletools.genops(archive.read("archive/data.pkl")):
            if value == "_metadata":
                break
            if op.name == "BINUNICODE" and value not in ("storage", "cpu"):
                names.append(value)
        if len(names) != 88 or not all(key.isdigit() for key in names[1::2]):
            raise ValueError("Unexpected storage layout")
        return {name: archive.read("archive/data/" + key)
                for name, key in zip(names[::2], names[1::2])}


# Only the wire types used below from onnx/onnx.proto (IR 8, opset 13).
def varint(number):
    result = bytearray()
    while number >= 128:
        result.append(128 | (number & 127))
        number >>= 7
    result.append(number)
    return bytes(result)


def field(number, value):
    if isinstance(value, int):
        return varint(number << 3) + varint(value)
    if isinstance(value, float):
        return varint((number << 3) | 5) + struct.pack("<f", value)
    if isinstance(value, str):
        value = value.encode("utf-8")
    return varint((number << 3) | 2) + varint(len(value)) + value


def attribute(name, value):
    if isinstance(value, list):
        data = field(20, 7) + b"".join(field(8, i) for i in value)  # INTS
    elif isinstance(value, float):
        data = field(20, 1) + field(2, value)  # FLOAT
    else:
        data = field(20, 2) + field(3, value)  # INT
    return field(1, name) + data


def matrix(name, columns):
    dims = field(1, field(2, "N")) + field(1, field(1, columns))
    tensor_type = field(1, 1) + field(2, dims)
    return field(1, name) + field(2, field(1, tensor_type))


def export(weights):
    tensors, nodes = [], []

    def tensor(name, *shape):
        data = weights[name]
        size = 8 if name == "shape" else 4
        for dim in shape:
            size *= dim
        if len(data) != size:
            raise ValueError("Unexpected tensor size for " + name)
        dims = b"".join(field(1, dim) for dim in shape)
        dtype = 7 if name == "shape" else 1  # INT64 or FLOAT
        tensors.append(field(5, dims + field(2, dtype) + field(8, name) + field(9, data)))
        return name

    def node(op, output, *inputs, **attrs):
        args = b"".join(field(1, name) for name in inputs)
        options = b"".join(field(5, attribute(k, v)) for k, v in attrs.items())
        nodes.append(field(1, args + field(2, output) + field(4, op) + options))
        return output

    # Frames are normalized in the host. Zero copies the dynamic batch size.
    weights["shape"] = struct.pack("<4q", 0, 1, 1024, 1)
    x = node("Reshape", "waveform", "frames", tensor("shape", 4))
    channels = 1
    for i, filters in enumerate([128, 16, 16, 16, 32, 64], 1):
        conv = "conv" + str(i)
        kernel = 512 if i == 1 else 64
        x = node("Conv", conv, x,
                 tensor(conv + ".weight", filters, channels, kernel, 1),
                 tensor(conv + ".bias", filters),
                 strides=[4 if i == 1 else 1, 1],
                 pads=[254, 0, 254, 0] if i == 1 else [31, 0, 32, 0])
        x = node("Relu", conv + "_relu", x)
        stats = [tensor(conv + "_BN." + suffix, filters)
                 for suffix in ("weight", "bias", "running_mean", "running_var")]
        x = node("BatchNormalization", conv + "_BN", x, *stats, epsilon=0.001)
        x = node("MaxPool", conv + "_pool", x, kernel_shape=[2, 1], strides=[2, 1])
        channels = filters

    x = node("Transpose", "time_major", x, perm=[0, 2, 1, 3])
    x = node("Flatten", "features", x)
    x = node("Gemm", "logits", x, tensor("classifier.weight", 360, 256),
             tensor("classifier.bias", 360), transB=1)
    node("Sigmoid", "salience", x)
    graph = (b"".join(nodes) + field(2, "crepe-tiny") + b"".join(tensors)
             + field(11, matrix("frames", 1024)) + field(12, matrix("salience", 360)))
    return field(1, 8) + field(7, graph) + field(8, field(2, 13))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkpoint", type=Path)
    parser.add_argument("model", type=Path)
    args = parser.parse_args()
    model = export(read_weights(args.checkpoint))
    args.model.parent.mkdir(parents=True, exist_ok=True)
    args.model.write_bytes(model)
    print(args.model, hashlib.sha256(model).hexdigest())
