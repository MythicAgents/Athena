import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.plugin_utilities import DirectSubcommandBase


def _normalize_token_id_alias(data: dict) -> dict:
    if "id" in data and "token_id" not in data:
        data = {**data, "token_id": data["id"]}
    if isinstance(data.get("token_id"), bool):
        raise ValueError("A positive integer token ID (token_id) is required.")
    return data


class TokenRemoveArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="token_id",
                cli_name="token_id",
                display_name="Token ID",
                description="ID of the tracked token to remove",
                type=ParameterType.Number,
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
        if raw.startswith("{"):
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError as exc:
                raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc
            if not isinstance(parsed, dict):
                raise ValueError("JSON arguments must be a JSON object.")
            self.load_args_from_dictionary(_normalize_token_id_alias(parsed))
            return
        load_json_arguments(self, require_args=True, usage=TokenRemoveCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(_normalize_token_id_alias(dictionary_arguments))


class TokenRemoveCommand(DirectSubcommandBase):
    cmd = "token-remove"
    parent_command = "token"
    needs_admin = False
    script_only = False
    help_cmd = "token-remove <token_id>"
    description = "Remove a tracked impersonation token from the agent"
    version = 1
    author = "@checkymander"
    argument_class = TokenRemoveArguments
    browser_script = BrowserScript(script_name="token", author="@checkymander")
    attackmapping = ["T1134"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        token_id = taskData.args.get_arg("token_id")
        if token_id is None or isinstance(token_id, bool) or not isinstance(token_id, int) or token_id <= 0:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="A positive integer token ID (token_id) is required.",
            )

        return self.dispatch_to_parent(
            taskData,
            "remove",
            display_params=f"remove token {token_id}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
