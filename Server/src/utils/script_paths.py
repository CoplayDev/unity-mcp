def script_directory(path: str) -> str:
    """Mark a known directory unambiguously when sending it to manage_script."""
    # Unity strips the last segment of paths ending in .cs for legacy callers
    # that pass a full filename. Keep that behavior for those callers only.
    return path + "/" if path.lower().endswith(".cs") else path


def split_script_path(path: str, *, ignore_case: bool = False) -> tuple[str, str]:
    """Split a script filename without treating repeated path segments as typos."""
    parent, _, filename = path.replace("\\", "/").rpartition("/")
    # Keep the script CLI's exact suffix match for destructive operations.
    has_suffix = (filename.lower() if ignore_case else filename).endswith(".cs")
    name = filename[:-3] if has_suffix else filename
    return name, script_directory(parent or "Assets")
