"""
Exports Demucs's htdemucs model to ONNX for Cuepoint's stem separation (STEMS mode on the decks).

ONNX has no inverse STFT, so the model is exported without its spectrogram at either end: it takes a 7.8-second
segment of stereo audio at 44.1 kHz and that segment's spectrogram (complex values as channels), and gives back each
stem's spectrogram and time branch. Cuepoint does the STFT and inverse STFT itself (Audio/Stems/Demucs.cs).

    python -m venv env
    env\\Scripts\\python -m pip install torch==2.4.1 --index-url https://download.pytorch.org/whl/cpu
    env\\Scripts\\python -m pip install demucs==4.0.1 onnx onnxruntime
    env\\Scripts\\python tools\\export_demucs.py

It writes %LOCALAPPDATA%\\Cuepoint\\models\\htdemucs.onnx, where Cuepoint looks, unless given another path. Demucs
downloads the weights (MIT licence) from Meta the first time.
"""

import contextlib
import math
import os
import sys

import numpy as np
import torch
import torch.nn.functional as F
from demucs.htdemucs import HTDemucs
from demucs.pretrained import get_model
from einops import rearrange


def _std(x, mean, dims):
    # As torch's std (with n - 1), but with the count a constant, so the graph doesn't read the input's shape.
    n = math.prod(x.shape[d] for d in dims)
    return (((x - mean) ** 2).sum(dim=dims, keepdim=True) / (n - 1)).sqrt()


# Core ML can't take a convolution with any dimension (of its input, weights or output) over this: it's the widest a
# Metal texture can be. The time branch's convolutions run along up to 343,980 samples.
CORE_ML_LIMIT = 16384


def _length(x):
    # The input's length as a number, so the graph doesn't read the input's shape to work out where to split it.
    return int(x.shape[-1])


def _zeros_either_side(x, left, right):
    # As F.pad, but made of a Concat, which Core ML takes, rather than ONNX's Pad, which ONNX Runtime doesn't give it.
    rest = [int(d) for d in x.shape[:-1]]
    parts = []
    if left:
        parts.append(torch.zeros(*rest, left, dtype=x.dtype))
    parts.append(x)
    if right:
        parts.append(torch.zeros(*rest, right, dtype=x.dtype))
    return torch.cat(parts, dim=-1) if len(parts) > 1 else x


def _spans(total, most):
    # [start, end) pieces of 0..total, as even as can be, none longer than most.
    count = -(-total // most)
    size = -(-total // count)
    return [(start, min(start + size, total)) for start in range(0, total, size)]


class SplitConv1d(torch.nn.Module):
    """A Conv1d over a long input done as convolutions over pieces of it no longer than Core ML takes, put together."""

    def __init__(self, conv: torch.nn.Conv1d):
        super().__init__()
        assert conv.groups == 1 and conv.padding_mode == "zeros" and isinstance(conv.padding, tuple)
        self.conv = conv

    def forward(self, x):
        c = self.conv
        if _length(x) + 2 * c.padding[0] <= CORE_ML_LIMIT:
            return c(x)
        x = _zeros_either_side(x, c.padding[0], c.padding[0])
        stride, reach = c.stride[0], c.dilation[0] * (c.kernel_size[0] - 1) + 1
        outputs = (_length(x) - reach) // stride + 1
        # Each piece's input, (n - 1) * stride + reach long for n outputs, has to fit too.
        most = min(CORE_ML_LIMIT, (CORE_ML_LIMIT - reach) // stride + 1)
        pieces = [
            F.conv1d(x[..., start * stride : (end - 1) * stride + reach], c.weight, c.bias, stride, 0, c.dilation)
            for start, end in _spans(outputs, most)
        ]
        return torch.cat(pieces, dim=-1)


class SplitConvTranspose1d(torch.nn.Module):
    """A ConvTranspose1d over a long input done over pieces of it, each piece's output added where they overlap."""

    def __init__(self, conv: torch.nn.ConvTranspose1d):
        super().__init__()
        assert conv.groups == 1 and conv.padding == (0,) and conv.output_padding == (0,) and conv.dilation == (1,)
        assert conv.kernel_size[0] >= conv.stride[0]
        self.conv = conv

    def forward(self, x):
        c = self.conv
        if _length(x) <= CORE_ML_LIMIT:
            return c(x)
        overlap = c.kernel_size[0] - c.stride[0]
        out = None
        # Each piece's output, (n - 1) * stride + kernel long for n inputs, is kept to the limit too.
        most = (CORE_ML_LIMIT - c.kernel_size[0]) // c.stride[0] + 1
        for start, end in _spans(_length(x), most):
            piece = F.conv_transpose1d(x[..., start:end], c.weight, None, c.stride)
            if out is None:
                out = piece
            elif overlap:
                out = torch.cat([out[..., :-overlap], out[..., -overlap:] + piece[..., :overlap], piece[..., overlap:]], dim=-1)
            else:
                out = torch.cat([out, piece], dim=-1)
        return out if c.bias is None else out + c.bias[:, None]


@contextlib.contextmanager
def pads_as_concats():
    """
    Has F.pad with zeros along the last axis alone, as Demucs pads the time branch to a whole number of strides, done
    with a Concat of zeros: ONNX Runtime gives Core ML no Pad in an ML program, so each cut the model in two.
    """
    pad = F.pad

    def concat_pad(x, padding, mode="constant", value=None):
        if mode == "constant" and not value and len(padding) == 2:
            return _zeros_either_side(x, int(padding[0]), int(padding[1]))
        return pad(x, padding, mode, value)

    F.pad = concat_pad
    try:
        yield
    finally:
        F.pad = pad


def split_long_convolutions(model):
    """Swaps each 1D convolution and transposed convolution for one that splits a long input for Core ML."""
    count = 0
    for parent in list(model.modules()):
        for name, child in list(parent.named_children()):
            if type(child) is torch.nn.Conv1d:
                setattr(parent, name, SplitConv1d(child))
                count += 1
            elif type(child) is torch.nn.ConvTranspose1d:
                setattr(parent, name, SplitConvTranspose1d(child))
                count += 1
    return count


class Core(torch.nn.Module):
    """HTDemucs.forward from just after its STFT to just before its inverse STFT."""

    def __init__(self, model: HTDemucs):
        super().__init__()
        self.m = model

    def forward(self, mix, mag):
        m = self.m
        x = mag
        B, C, Fq, T = x.shape
        mean = x.mean(dim=(1, 2, 3), keepdim=True)
        std = _std(x, mean, (1, 2, 3))
        x = (x - mean) / (1e-5 + std)

        xt = mix
        meant = xt.mean(dim=(1, 2), keepdim=True)
        stdt = _std(xt, meant, (1, 2))
        xt = (xt - meant) / (1e-5 + stdt)

        saved, saved_t, lengths, lengths_t = [], [], [], []
        for idx, encode in enumerate(m.encoder):
            lengths.append(x.shape[-1])
            inject = None
            if idx < len(m.tencoder):
                lengths_t.append(xt.shape[-1])
                tenc = m.tencoder[idx]
                xt = tenc(xt)
                if not tenc.empty:
                    saved_t.append(xt)
                else:
                    inject = xt
            x = encode(x, inject)
            if idx == 0 and m.freq_emb is not None:
                frs = torch.arange(x.shape[-2], device=x.device)
                emb = m.freq_emb(frs).t()[None, :, :, None].expand_as(x)
                x = x + m.freq_emb_scale * emb
            saved.append(x)

        if m.crosstransformer:
            if m.bottom_channels:
                b, c, f, t = x.shape
                x = rearrange(x, "b c f t-> b c (f t)")
                x = m.channel_upsampler(x)
                x = rearrange(x, "b c (f t)-> b c f t", f=f)
                xt = m.channel_upsampler_t(xt)
            x, xt = m.crosstransformer(x, xt)
            if m.bottom_channels:
                x = rearrange(x, "b c f t-> b c (f t)")
                x = m.channel_downsampler(x)
                x = rearrange(x, "b c (f t)-> b c f t", f=f)
                xt = m.channel_downsampler_t(xt)

        for idx, decode in enumerate(m.decoder):
            skip = saved.pop(-1)
            x, pre = decode(x, skip, lengths.pop(-1))
            offset = m.depth - len(m.tdecoder)
            if idx >= offset:
                tdec = m.tdecoder[idx - offset]
                length_t = lengths_t.pop(-1)
                if tdec.empty:
                    pre = pre[:, :, 0]
                    xt, _ = tdec(pre, None, length_t)
                else:
                    skip = saved_t.pop(-1)
                    xt, _ = tdec(xt, skip, length_t)

        S = len(m.sources)
        x = x.view(B, S, -1, Fq, T)
        x = x * std[:, None] + mean[:, None]
        xt = xt.view(B, S, -1, mix.shape[-1])
        xt = xt * stdt[:, None] + meant[:, None]
        return x, xt


def gather_by_lists(path):
    """
    Rewrites each Gather by a single index (a scalar) as a Gather by a list of that one index and a Squeeze, which
    give the same. Core ML can't take a Gather by a scalar, and the attention splits its packed queries, keys and
    values with them (proj[0], proj[1], proj[2]), so each one cut the model into another piece for Core ML, run on the
    processor between them.
    """
    import onnx
    from onnx import helper, numpy_helper

    model = onnx.load(path)
    graph = model.graph
    constants = {init.name: numpy_helper.to_array(init) for init in graph.initializer}
    for node in graph.node:
        if node.op_type == "Constant" and node.attribute and node.attribute[0].name == "value":
            constants[node.output[0]] = numpy_helper.to_array(node.attribute[0].t)

    nodes, rewritten = [], 0
    for node in graph.node:
        index = constants.get(node.input[1]) if node.op_type == "Gather" else None
        if index is None or index.ndim != 0:
            nodes.append(node)
            continue
        axis = next((a.i for a in node.attribute if a.name == "axis"), 0)
        name = node.name or node.output[0]
        graph.initializer.extend([
            numpy_helper.from_array(index.reshape(1), f"{name}/index"),
            numpy_helper.from_array(np.array([axis], dtype=np.int64), f"{name}/axis"),
        ])
        listed = f"{name}/listed"
        nodes.append(helper.make_node("Gather", [node.input[0], f"{name}/index"], [listed], name=f"{name}/by_list", axis=axis))
        nodes.append(helper.make_node("Squeeze", [listed, f"{name}/axis"], list(node.output), name=f"{name}/squeeze"))
        rewritten += 1

    # The scalars the Gathers were by, now used by nothing.
    used = {name for node in nodes for name in node.input} | {output.name for output in graph.output}
    nodes = [node for node in nodes if node.op_type != "Constant" or node.output[0] in used]
    unused = [init for init in graph.initializer if init.name not in used]
    for init in unused:
        graph.initializer.remove(init)

    del graph.node[:]
    graph.node.extend(nodes)
    onnx.checker.check_model(model)
    onnx.save(model, path)
    print("Gathers by a single index made Gathers by a list:", rewritten)


def main():
    default = os.path.join(os.environ.get("LOCALAPPDATA", "."), "Cuepoint", "models", "htdemucs.onnx")
    out = sys.argv[1] if len(sys.argv) > 1 else default
    torch.set_num_threads(max(1, (os.cpu_count() or 2) // 2))

    model: HTDemucs = get_model("htdemucs").models[0]
    model.eval()
    assert model.cac and model.use_train_segment
    assert list(model.sources) == ["drums", "bass", "other", "vocals"], model.sources

    # The attention's fast path is one fused operator ONNX doesn't have.
    torch.backends.mha.set_fastpath_enabled(False)

    length = int(model.segment * model.samplerate)
    mix = torch.randn(1, 2, length) * 0.1
    with torch.no_grad():
        z = model._spec(mix)
        mag = model._magnitude(z)
        core = Core(model).eval()

        # The core with Demucs's own STFT either side must be the whole model.
        x, xt = core(mix, mag)
        whole = xt + model._ispec(model._mask(z, x), length)
        print("core against the whole model, largest difference:", (whole - model(mix)).abs().max().item())

        # The time branch's long convolutions split for Core ML, which must change nothing.
        print("convolutions split for Core ML:", split_long_convolutions(core))
        with pads_as_concats():
            sx, sxt = core(mix, mag)
            print("split against not, largest difference:", (sx - x).abs().max().item(), (sxt - xt).abs().max().item())

            os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
            torch.onnx.export(
                core,
                (mix, mag),
                out,
                input_names=["mix", "spec"],
                output_names=["spec_out", "time_out"],
                opset_version=17,
                do_constant_folding=True,
            )
    gather_by_lists(out)

    import onnxruntime as ort

    options = ort.SessionOptions()
    options.intra_op_num_threads = max(1, (os.cpu_count() or 2) // 2)
    session = ort.InferenceSession(out, options, providers=["CPUExecutionProvider"])
    ox, oxt = session.run(None, {"mix": mix.numpy(), "spec": mag.numpy()})
    print("ONNX against PyTorch, largest difference:", np.abs(ox - x.numpy()).max(), np.abs(oxt - xt.numpy()).max())
    print("wrote", out, os.path.getsize(out) // (1 << 20), "MB")


if __name__ == "__main__":
    main()
