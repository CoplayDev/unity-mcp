"""UI CLI commands - placeholder for future implementation."""

import click
from typing import Optional

from cli.commands.component import add_component
from cli.utils.config import get_config
from cli.utils.output import format_output, print_success
from cli.utils.connection import created_object_id, run_command, handle_unity_errors


@click.group()
def ui():
    """UI operations - create and modify UI elements."""
    pass


@ui.command("create-canvas")
@click.argument("name")
@click.option(
    "--render-mode",
    type=click.Choice(
        ["ScreenSpaceOverlay", "ScreenSpaceCamera", "WorldSpace"]),
    default="ScreenSpaceOverlay",
    help="Canvas render mode."
)
@handle_unity_errors
def create_canvas(name: str, render_mode: str):
    """Create a new Canvas.

    \b
    Examples:
        unity-mcp ui create-canvas "MainUI"
        unity-mcp ui create-canvas "WorldUI" --render-mode WorldSpace
    """
    config = get_config()

    # Step 1: Create empty GameObject
    result = run_command("manage_gameobject", {
        "action": "create",
        "name": name,
    }, config)

    target = created_object_id(result)
    if target is None:
        click.echo(format_output(result, config.format))
        return

    render_mode_value = {"ScreenSpaceOverlay": 0, "ScreenSpaceCamera": 1, "WorldSpace": 2}[render_mode]
    for component in ("Canvas", "CanvasScaler", "GraphicRaycaster"):
        properties = {"renderMode": render_mode_value} if component == "Canvas" else {}
        if not add_component(target, component, **properties):
            return

    click.echo(format_output(result, config.format))
    print_success(f"Created Canvas: {name}")


@ui.command("create-text")
@click.argument("name")
@click.option(
    "--parent", "-p",
    required=True,
    help="Parent Canvas or UI element."
)
@click.option(
    "--text", "-t",
    default="New Text",
    help="Initial text content."
)
@click.option(
    "--position",
    nargs=2,
    type=float,
    default=(0, 0),
    help="Anchored position X Y."
)
@handle_unity_errors
def create_text(name: str, parent: str, text: str, position: tuple):
    """Create a UI Text element (TextMeshPro).

    \b
    Examples:
        unity-mcp ui create-text "TitleText" --parent "MainUI" --text "Hello World"
    """
    config = get_config()

    # Step 1: Create empty GameObject with parent
    result = run_command("manage_gameobject", {
        "action": "create",
        "name": name,
        "parent": parent,
        "position": list(position),
    }, config)

    target = created_object_id(result)
    if target is None:
        click.echo(format_output(result, config.format))
        return

    if not add_component(target, "TextMeshProUGUI", text=text):
        return

    click.echo(format_output(result, config.format))
    print_success(f"Created Text: {name}")


@ui.command("create-button")
@click.argument("name")
@click.option(
    "--parent", "-p",
    required=True,
    help="Parent Canvas or UI element."
)
@click.option(
    "--text", "-t",
    default="Button",
    help="Button label text."
)
@handle_unity_errors
def create_button(name: str, parent: str, text: str):  # text current placeholder
    """Create a UI Button.

    \b
    Examples:
        unity-mcp ui create-button "StartButton" --parent "MainUI" --text "Start Game"
    """
    config = get_config()

    # Step 1: Create empty GameObject with parent
    result = run_command("manage_gameobject", {
        "action": "create",
        "name": name,
        "parent": parent,
    }, config)

    target = created_object_id(result)
    if target is None:
        click.echo(format_output(result, config.format))
        return

    for component in ("Image", "Button"):
        if not add_component(target, component):
            return

    label = run_command("manage_gameobject", {
        "action": "create",
        "name": f"{name}_Label",
        "parent": target,
    }, config)
    label_id = created_object_id(label)
    if label_id is None:
        click.echo(format_output(label, config.format))
        return
    if not add_component(label_id, "TextMeshProUGUI", text=text):
        return

    click.echo(format_output(result, config.format))
    print_success(f"Created Button: {name} (with label '{text}')")


@ui.command("create-image")
@click.argument("name")
@click.option(
    "--parent", "-p",
    required=True,
    help="Parent Canvas or UI element."
)
@click.option(
    "--sprite", "-s",
    default=None,
    help="Sprite asset path."
)
@handle_unity_errors
def create_image(name: str, parent: str, sprite: Optional[str]):
    """Create a UI Image.

    \b
    Examples:
        unity-mcp ui create-image "Background" --parent "MainUI"
        unity-mcp ui create-image "Icon" --parent "MainUI" --sprite "Assets/Sprites/icon.png"
    """
    config = get_config()

    # Step 1: Create empty GameObject with parent
    result = run_command("manage_gameobject", {
        "action": "create",
        "name": name,
        "parent": parent,
    }, config)

    target = created_object_id(result)
    if target is None:
        click.echo(format_output(result, config.format))
        return

    properties = {"sprite": sprite} if sprite else {}
    if not add_component(target, "Image", **properties):
        return

    click.echo(format_output(result, config.format))
    print_success(f"Created Image: {name}")
