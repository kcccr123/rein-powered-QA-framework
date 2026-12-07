"""Filesystem paths that work past the Win32 MAX_PATH limit."""

from __future__ import annotations

import os
from pathlib import Path


def extended_length(path: Path) -> str:
    """Address path so it and every path joined under it work past 260 characters.

    Win32 rejects longer paths as not found unless they carry the
    extended-length prefix; paths joined under a prefixed root inherit it.
    Other platforms have no such limit and get the path unchanged.
    """
    if os.name != "nt":
        return str(path)
    resolved = os.path.abspath(str(path))
    if resolved.startswith("\\\\?\\"):
        return resolved
    if resolved.startswith("\\\\"):
        return "\\\\?\\UNC\\" + resolved.lstrip("\\")
    return "\\\\?\\" + resolved
