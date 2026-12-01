"""Lower the built-in models' peak GPU memory without changing their output.

Spandrel 0.4.2's DAT (PBRify V4, TextureDAT2) computes window attention for every window of
the whole image at once, builds a dense shifted-window mask for the whole image in every
shifted block (about 1.1 GB for a 1024x1024 texture, almost all zeros), and keeps
full-resolution intermediates alive until each attention forward returns. The subclasses
below replace only those forwards. They run the same operations in the same order on the
same values, but over chunks of windows, with only the non-zero border masks on the GPU,
and they release intermediates as soon as nothing reads them. Skipping an all-zero mask
add can only turn a -0.0 score into +0.0, which softmax maps to the same weight.

DAT's and ESRGAN's (HDCube3) upscaling tails run at up to 4x resolution and set the peak
once attention is bounded; they run in overlapping horizontal bands (see TAIL_BAND_PIXELS).

`bound_model_memory` swaps the class of matching module instances in a loaded model, so
weights and state dicts are untouched. It does nothing for other Spandrel versions, whose
forwards these copies may no longer match.
"""
from __future__ import annotations

import os
from collections import OrderedDict

import spandrel
import torch
import torch.nn.functional as F
from spandrel.architectures.DAT.__arch import DAT as dat_arch
from spandrel.architectures.ESRGAN.__arch import RRDB as esrgan_arch

SUPPORTED_SPANDREL_VERSION = "0.4.2"
BOUNDED_MEMORY_ENV = "FFXI_TEXTURE_FOUNDRY_BOUNDED_MEMORY"  # "0" disables, for A/B checks

# 256 windows of 8x32 tokens is one 256x256-pixel region: about 100 MB of BF16 scores.
WINDOWS_PER_CHUNK = 256
_MASK_CACHE_SIZE = 8

# The upscaling tails (3x3 convolutions, pixel shuffle, nearest upsampling) only read
# neighbouring rows, so they run in horizontal bands of about this many input pixels. Three
# extra input rows on each side cover their receptive field with room to spare; the overlap
# is computed and discarded. This is the same arithmetic, but convolution libraries may pick
# a different algorithm for a band's shape: on an RTX 5080 (cuDNN, BF16/FP16) every tested
# band was bit-identical, while CPU float32 differed by up to 2.4e-7, far below one 8-bit
# level, like the batch-size variation `upscale_images` already accepts.
TAIL_BAND_PIXELS = 128 * 1024
TAIL_HALO_ROWS = 3


def _banded_tail(run, x: torch.Tensor) -> torch.Tensor:
    height, width = int(x.shape[2]), int(x.shape[3])
    rows = max(16, TAIL_BAND_PIXELS // max(1, width))
    if height <= rows:
        return run(x)
    out = None
    for top in range(0, height, rows):
        bottom = min(height, top + rows)
        first, last = max(0, top - TAIL_HALO_ROWS), min(height, bottom + TAIL_HALO_ROWS)
        y = run(x[:, :, first:last])
        scale = int(y.shape[2]) // (last - first)
        y = y[:, :, (top - first) * scale : (bottom - first) * scale]
        if out is None:
            out = y.new_empty((x.shape[0], y.shape[1], height * scale, y.shape[3]))
        out[:, :, top * scale : bottom * scale] = y
        del y
    return out


class _SparseWindowMask:
    """The shifted-window mask restricted to the windows where it is not all zero."""

    def __init__(self, dense: torch.Tensor, device: torch.device) -> None:
        self.windows = int(dense.shape[0])
        hit = dense.flatten(1).ne(0).any(dim=1).cpu()
        index = hit.nonzero().flatten()
        self.masks = dense[index.to(dense.device)].to(device)
        self.slots = torch.full((self.windows,), -1, dtype=torch.long)
        self.slots[index] = torch.arange(index.numel())

    def add_to(self, attn: torch.Tensor, start: int, stop: int) -> torch.Tensor:
        slots = self.slots[torch.arange(start, stop) % self.windows]
        rows = (slots >= 0).nonzero().flatten()
        if rows.numel() == 0:
            return attn
        masks = self.masks[slots[rows].to(self.masks.device)].unsqueeze(1)
        rows = rows.to(attn.device)
        attn[rows] = attn[rows] + masks
        return attn


_mask_cache: OrderedDict[tuple, tuple[_SparseWindowMask, _SparseWindowMask]] = OrderedDict()


def clear_mask_cache() -> None:
    """Drop cached border masks (a few tens of MB per large size) between DATs."""
    _mask_cache.clear()


def _shifted_masks(module: torch.nn.Module, height: int, width: int, x: torch.Tensor):
    key = (tuple(module.split_size), tuple(module.shift_size), height, width, x.dtype, x.device)
    cached = _mask_cache.get(key)
    if cached is None:
        dense_0, dense_1 = module.calculate_mask(height, width, dtype=x.dtype)
        cached = (_SparseWindowMask(dense_0, x.device), _SparseWindowMask(dense_1, x.device))
        del dense_0, dense_1
        _mask_cache[key] = cached
        while len(_mask_cache) > _MASK_CACHE_SIZE:
            _mask_cache.popitem(last=False)
    else:
        _mask_cache.move_to_end(key)
    return cached



class BoundedSpatialAttention(dat_arch.Spatial_Attention):
    def forward(self, qkv, H, W, mask=None):
        q, k, v = qkv[0], qkv[1], qkv[2]
        B, L, C = q.shape
        assert L == H * W, "flatten img_tokens has wrong size"
        q = self.im2win(q, H, W)
        k = self.im2win(k, H, W)
        v = self.im2win(v, H, W)
        bias = None
        if self.position_bias:
            pos = self.pos(self.rpe_biases)
            bias = (
                pos[self.relative_position_index.view(-1)]
                .view(self.H_sp * self.W_sp, self.H_sp * self.W_sp, -1)
                .permute(2, 0, 1)
                .contiguous()
                .unsqueeze(0)
            )
        if isinstance(mask, torch.Tensor):
            mask = _SparseWindowMask(mask, q.device)
        out = torch.empty_like(v)
        for start in range(0, q.shape[0], WINDOWS_PER_CHUNK):
            stop = min(start + WINDOWS_PER_CHUNK, q.shape[0])
            attn = (q[start:stop] * self.scale) @ k[start:stop].transpose(-2, -1)
            if bias is not None:
                attn = attn + bias
            if mask is not None:
                attn = mask.add_to(attn, start, stop)
            attn = F.softmax(attn, dim=-1, dtype=attn.dtype)
            attn = self.attn_drop(attn)
            out[start:stop] = attn @ v[start:stop]
            del attn
        del q, k, v
        x = out.transpose(1, 2).reshape(-1, self.H_sp * self.W_sp, C)
        del out
        return dat_arch.windows2img(x, self.H_sp, self.W_sp, H, W)


class BoundedAdaptiveSpatialAttention(dat_arch.Adaptive_Spatial_Attention):
    def forward(self, x, H, W):
        B, L, C = x.shape
        assert L == H * W, "flatten img_tokens has wrong size"

        qkv = self.qkv(x).reshape(B, -1, 3, C).permute(2, 0, 1, 3)
        v = qkv[2].transpose(-2, -1).contiguous().view(B, C, H, W)

        max_split_size = max(self.split_size[0], self.split_size[1])
        pad_l = pad_t = 0
        pad_r = (max_split_size - W % max_split_size) % max_split_size
        pad_b = (max_split_size - H % max_split_size) % max_split_size

        qkv = qkv.reshape(3 * B, H, W, C).permute(0, 3, 1, 2)
        qkv = F.pad(qkv, (pad_l, pad_r, pad_t, pad_b)).reshape(3, B, C, -1).transpose(-2, -1)
        _H = pad_b + H
        _W = pad_r + W
        _L = _H * _W

        if (self.rg_idx % 2 == 0 and self.b_idx > 0 and (self.b_idx - 2) % 4 == 0) or (
            self.rg_idx % 2 != 0 and self.b_idx % 4 == 0
        ):
            qkv = qkv.view(3, B, _H, _W, C)
            qkv_0 = torch.roll(
                qkv[:, :, :, :, : C // 2],
                shifts=(-self.shift_size[0], -self.shift_size[1]),
                dims=(2, 3),
            ).view(3, B, _L, C // 2)
            qkv_1 = torch.roll(
                qkv[:, :, :, :, C // 2 :],
                shifts=(-self.shift_size[1], -self.shift_size[0]),
                dims=(2, 3),
            ).view(3, B, _L, C // 2)
            del qkv

            if self.patches_resolution != _H or self.patches_resolution != _W:
                mask_0, mask_1 = _shifted_masks(self, _H, _W, x)
            else:
                mask_0, mask_1 = self.attn_mask_0, self.attn_mask_1

            x1 = self.attns[0](qkv_0, _H, _W, mask=mask_0)
            del qkv_0
            x1 = torch.roll(x1, shifts=(self.shift_size[0], self.shift_size[1]), dims=(1, 2))
            x1 = x1[:, :H, :W, :].reshape(B, L, C // 2)
            x2 = self.attns[1](qkv_1, _H, _W, mask=mask_1)
            del qkv_1
            x2 = torch.roll(x2, shifts=(self.shift_size[1], self.shift_size[0]), dims=(1, 2))
            x2 = x2[:, :H, :W, :].reshape(B, L, C // 2)
        else:
            x1 = self.attns[0](qkv[:, :, :, : C // 2], _H, _W)[:, :H, :W, :].reshape(B, L, C // 2)
            x2 = self.attns[1](qkv[:, :, :, C // 2 :], _H, _W)[:, :H, :W, :].reshape(B, L, C // 2)
            del qkv
        attened_x = torch.cat([x1, x2], dim=2)
        del x1, x2

        conv_x = self.dwconv(v)
        del v

        channel_map = (
            self.channel_interaction(conv_x).permute(0, 2, 3, 1).contiguous().view(B, 1, C)
        )
        attention_reshape = attened_x.transpose(-2, -1).contiguous().view(B, C, H, W)
        spatial_map = self.spatial_interaction(attention_reshape)
        del attention_reshape

        attened_x = attened_x * torch.sigmoid(channel_map)
        conv_x = torch.sigmoid(spatial_map) * conv_x
        conv_x = conv_x.permute(0, 2, 3, 1).contiguous().view(B, L, C)

        x = attened_x + conv_x
        del attened_x, conv_x

        x = self.proj(x)
        x = self.proj_drop(x)
        return x


class BoundedAdaptiveChannelAttention(dat_arch.Adaptive_Channel_Attention):
    def forward(self, x, H, W):
        B, N, C = x.shape
        qkv = self.qkv(x).reshape(B, N, 3, self.num_heads, C // self.num_heads)
        qkv = qkv.permute(2, 0, 3, 1, 4)
        q, k, v = qkv[0], qkv[1], qkv[2]

        q = q.transpose(-2, -1)
        k = k.transpose(-2, -1)
        v = v.transpose(-2, -1)

        v_ = v.reshape(B, C, N).contiguous().view(B, C, H, W)

        q = torch.nn.functional.normalize(q, dim=-1)
        k = torch.nn.functional.normalize(k, dim=-1)

        attn = (q @ k.transpose(-2, -1)) * self.temperature
        del q, k
        attn = attn.softmax(dim=-1)
        attn = self.attn_drop(attn)

        attened_x = (attn @ v).permute(0, 3, 1, 2).reshape(B, N, C)
        del attn, v, qkv

        conv_x = self.dwconv(v_)
        del v_

        attention_reshape = attened_x.transpose(-2, -1).contiguous().view(B, C, H, W)
        channel_map = self.channel_interaction(attention_reshape)
        del attention_reshape
        spatial_map = (
            self.spatial_interaction(conv_x).permute(0, 2, 3, 1).contiguous().view(B, N, 1)
        )

        attened_x = attened_x * torch.sigmoid(spatial_map)
        conv_x = conv_x * torch.sigmoid(channel_map)
        conv_x = conv_x.permute(0, 2, 3, 1).contiguous().view(B, N, C)

        x = attened_x + conv_x
        del attened_x, conv_x

        x = self.proj(x)
        x = self.proj_drop(x)
        return x


class BoundedDAT(dat_arch.DAT):
    def forward(self, x):
        if self.upsampler != "pixelshuffle":
            return super().forward(x)
        self.mean = self.mean.type_as(x)
        x = (x - self.mean) * self.img_range
        x = self.conv_first(x)
        x = self.conv_after_body(self.forward_features(x)) + x
        x = self.conv_before_upsample(x)
        x = _banded_tail(lambda part: self.conv_last(self.upsample(part)), x)
        x = x / self.img_range + self.mean
        return x


class BoundedRRDBNet(esrgan_arch.RRDBNet):
    def forward(self, x):
        if self.shuffle_factor or len(self.model) < 3:
            return super().forward(x)
        x = self.model[1](self.model[0](x))  # first convolution and the residual body
        return _banded_tail(self.model[2:], x)


_REPLACEMENTS = (
    (dat_arch.Adaptive_Spatial_Attention, BoundedAdaptiveSpatialAttention),
    (dat_arch.Adaptive_Channel_Attention, BoundedAdaptiveChannelAttention),
    (dat_arch.Spatial_Attention, BoundedSpatialAttention),
    (dat_arch.DAT, BoundedDAT),
    (esrgan_arch.RRDBNet, BoundedRRDBNet),
)


def bound_model_memory(model: torch.nn.Module) -> int:
    """Swap in the bounded forwards for this model's DAT modules; return how many changed."""
    if os.environ.get(BOUNDED_MEMORY_ENV, "").strip() == "0":
        return 0
    if spandrel.__version__ != SUPPORTED_SPANDREL_VERSION:
        return 0
    changed = 0
    for module in model.modules():
        for original, bounded in _REPLACEMENTS:
            if type(module) is original:
                module.__class__ = bounded
                changed += 1
                break
    return changed
