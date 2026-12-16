from pathlib import PurePosixPath, PureWindowsPath


def _strip_matching_quotes(raw: str) -> str:
    text = raw.strip()
    if len(text) >= 2 and text[0] == text[-1] and text[0] in ('"', "'"):
        return text[1:-1].strip()
    return text


def _is_windows_drive(path: str) -> bool:
    return len(path) >= 2 and path[0].isalpha() and path[1] == ":"


def _is_windows_style(segment: str | None) -> bool:
    if not segment:
        return False
    return "\\" in segment or _is_windows_drive(segment) or segment.endswith("$")


def _parse_unc_path(cleaned: str) -> tuple[str | None, str | None, str | None]:
    remainder = cleaned[2:]
    if "\\" not in remainder:
        return (remainder or None, None, None)

    host, rest = remainder.split("\\", 1)
    host = host or None
    rest = rest.lstrip("\\")
    if not rest:
        return (host, None, None)

    ends_with_sep = rest.endswith("\\")
    parts = [part for part in PureWindowsPath(rest).parts if part and part != "\\"]
    if not parts:
        return (host, None, None)

    if ends_with_sep or len(parts) == 1:
        return (host, "\\".join(parts), None)

    return (host, "\\".join(parts[:-1]), parts[-1])


def _parse_windows_path(cleaned: str) -> tuple[str | None, str | None, str | None]:
    ends_with_sep = cleaned.endswith(("\\", "/"))
    win_path = PureWindowsPath(cleaned)
    if ends_with_sep or not win_path.name or win_path.name in (".", ".."):
        return (None, str(win_path), None)

    parent_str = str(win_path.parent)
    if parent_str == "." and not cleaned.startswith((".\\", "./")):
        return (None, None, win_path.name)

    return (None, parent_str, win_path.name)


def _parse_posix_path(cleaned: str) -> tuple[str | None, str | None, str | None]:
    ends_with_sep = cleaned.endswith("/")
    posix_path = PurePosixPath(cleaned)
    if ends_with_sep or not posix_path.name or posix_path.name in (".", ".."):
        return (None, str(posix_path), None)

    parent_str = str(posix_path.parent)
    if parent_str == "." and not cleaned.startswith("./"):
        return (None, None, posix_path.name)

    return (None, parent_str, posix_path.name)


def parse_file_path(path: str | None) -> tuple[str | None, str | None, str | None]:
    """Parse a Windows, UNC, or POSIX path into ``(host, folder_path, file_name)``.

    UNC paths omit the leading backslash on ``folder_path`` (e.g. ``C$\\Users``)
    so C# ``Path.Combine("\\\\" + host, path)`` joins host and share cleanly.
    """
    if not path:
        return (None, None, None)

    cleaned = _strip_matching_quotes(path)
    if not cleaned:
        return (None, None, None)

    if cleaned.startswith("\\\\"):
        return _parse_unc_path(cleaned)

    if _is_windows_drive(cleaned) or "\\" in cleaned:
        return _parse_windows_path(cleaned)

    return _parse_posix_path(cleaned)


def build_file_path(
    host: str | None,
    folder_path: str | None,
    file_name: str | None,
    *,
    is_windows: bool | None = None,
) -> str:
    """Reconstruct a path string from ``(host, folder_path, file_name)``."""
    clean_host = host.strip("\\") if host else None
    clean_folder = folder_path if folder_path else None
    clean_file = file_name if file_name else None

    if clean_host:
        rel_parts = [p for p in (clean_folder.lstrip("\\") if clean_folder else None, clean_file) if p]
        if not rel_parts:
            return f"\\\\{clean_host}"
        return f"\\\\{clean_host}\\{PureWindowsPath(*rel_parts)}"

    if not clean_folder and not clean_file:
        return ""

    use_windows = (
        is_windows
        if is_windows is not None
        else (_is_windows_style(clean_folder) or _is_windows_style(clean_file))
    )
    path_cls = PureWindowsPath if use_windows else PurePosixPath
    sep = "\\" if use_windows else "/"

    if not clean_file:
        return str(path_cls(clean_folder))
    if not clean_folder:
        return str(path_cls(clean_file))
    if clean_folder == ".":
        return f".{sep}{clean_file}"
    return str(path_cls(clean_folder) / clean_file)
