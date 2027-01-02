def script_directory(path: str) -> str:
    """Mark a known directory unambiguously when sending it to manage_script."""
    # Unity strips the last segment of paths ending in .cs for legacy callers
    # that pass a full filename. Keep that behavior for those callers only.
    return path + "/" if path.lower().endswith(".cs") else path
