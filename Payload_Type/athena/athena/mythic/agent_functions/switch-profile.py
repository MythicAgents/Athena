import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.path_utilities import strip_matching_quotes


def _normalize_profile_selector(raw_value: object) -> str:
    if isinstance(raw_value, bool):
        raise ValueError("Profile selector cannot be a boolean.")
    if raw_value is None:
        raise ValueError(f"A target profile name or index is required.\nUsage: {SwitchProfileCommand.help_cmd}")
    if isinstance(raw_value, int):
        if raw_value < 0:
            raise ValueError("Profile index must be a non-negative integer.")
        return str(raw_value)
    text = strip_matching_quotes(str(raw_value)).strip()
    if not text:
        raise ValueError(f"A target profile name or index is required.\nUsage: {SwitchProfileCommand.help_cmd}")
    if text.startswith("-") and text[1:].isdigit():
        raise ValueError("Profile index must be a non-negative integer.")
    return text


def _normalize_switch_dict(data: dict) -> dict:
    if "profile" in data:
        selector = _normalize_profile_selector(data["profile"])
    elif "index" in data:
        selector = _normalize_profile_selector(data["index"])
    elif "name" in data:
        selector = _normalize_profile_selector(data["name"])
    else:
        raise ValueError(f"A target profile name or index is required.\nUsage: {SwitchProfileCommand.help_cmd}")
    return {"profile": selector}


class SwitchProfileArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="profile",
                cli_name="profile",
                display_name="Profile",
                type=ParameterType.String,
                description="Target C2 profile name (e.g. http, websocket, github, discord, smb, zoom) or 0-based index (from list-profiles)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if not raw:
            raise ValueError(f"A target profile name or index is required.\nUsage: {SwitchProfileCommand.help_cmd}")
        if raw.startswith("{"):
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError as exc:
                raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc
            if not isinstance(parsed, dict):
                raise ValueError("JSON arguments must be a JSON object.")
            self.load_args_from_dictionary(_normalize_switch_dict(parsed))
            return
        self.add_arg("profile", _normalize_profile_selector(raw))

    async def parse_dictionary(self, dictionary_arguments):
        if not isinstance(dictionary_arguments, dict):
            raise ValueError("Arguments must be a dictionary.")
        self.load_args_from_dictionary(_normalize_switch_dict(dictionary_arguments))


class SwitchProfileCommand(CommandBase):
    cmd = "switch-profile"
    needs_admin = False
    help_cmd = "switch-profile <name|index>"
    description = "Switch the active egress/P2P C2 profile by name or index without re-checking in."
    version = 1
    author = "@checkymander"
    argument_class = SwitchProfileArguments
    browser_script = BrowserScript(script_name="switch-profile", author="@checkymander")
    attackmapping = ["T1071", "T1008"]
    attributes = CommandAttributes(
        load_only=False,
        builtin=True,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        selector = _normalize_profile_selector(taskData.args.get_arg("profile"))
        taskData.args.set_arg("profile", selector)
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"-> {selector}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
