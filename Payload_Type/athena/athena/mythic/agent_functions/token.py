import json

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments


def _normalize_token_args(data: dict) -> dict:
    normalized = dict(data)
    if "netonly" in normalized and "netOnly" not in normalized:
        normalized["netOnly"] = normalized["netonly"]
    if "id" in normalized and "token_id" not in normalized:
        normalized["token_id"] = normalized["id"]
    if isinstance(normalized.get("token_id"), bool):
        raise ValueError("A positive integer token ID (token_id) is required.")
    return normalized


class TokenArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                description="Token action to perform (prefer token-make, token-steal, token-list, token-remove)",
                type=ParameterType.ChooseOne,
                choices=["make", "steal", "list", "remove"],
                default_value="list",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="List",
                        ui_position=0,
                    ),
                    ParameterGroupInfo(
                        required=True,
                        group_name="Make",
                        ui_position=0,
                    ),
                    ParameterGroupInfo(
                        required=True,
                        group_name="Steal",
                        ui_position=0,
                    ),
                    ParameterGroupInfo(
                        required=True,
                        group_name="Remove",
                        ui_position=0,
                    ),
                ],
            ),
            CommandParameter(
                name="domain",
                cli_name="domain",
                display_name="Domain",
                description="The domain to log on to (set to . for local accounts)",
                type=ParameterType.String,
                default_value=".",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Make",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="username",
                cli_name="username",
                display_name="Username",
                description="The username to impersonate",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Make",
                        ui_position=2,
                    )
                ],
            ),
            CommandParameter(
                name="password",
                cli_name="password",
                display_name="Password",
                description="The user password",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Make",
                        ui_position=3,
                    )
                ],
            ),
            CommandParameter(
                name="netOnly",
                cli_name="netonly",
                display_name="NetOnly",
                description="Perform a LOGON32_LOGON_NEW_CREDENTIALS (netonly) logon",
                type=ParameterType.Boolean,
                default_value=True,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Make",
                        ui_position=4,
                    )
                ],
            ),
            CommandParameter(
                name="pid",
                cli_name="pid",
                display_name="PID",
                description="The PID of the process to impersonate",
                type=ParameterType.Number,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Steal",
                        ui_position=1,
                    ),
                ],
            ),
            CommandParameter(
                name="name",
                cli_name="name",
                display_name="Name",
                description="A descriptive name for the token",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Make",
                        ui_position=5,
                    ),
                ],
            ),
            CommandParameter(
                name="token_id",
                cli_name="token_id",
                display_name="Token ID",
                description="ID of the tracked token to remove",
                type=ParameterType.Number,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Remove",
                        ui_position=1,
                    ),
                ],
            ),
        ]

    def _set_parameter_group(self):
        action_param = next((a for a in self.args if a.name == "action"), None)
        if action_param is not None and action_param.user_supplied:
            action = (self.get_arg("action") or "").strip().lower()
            if action == "steal":
                self.parameter_group_name = "Steal"
            elif action == "make":
                self.parameter_group_name = "Make"
            elif action == "list":
                self.parameter_group_name = "List"
            elif action == "remove":
                self.parameter_group_name = "Remove"
            return

        if self.parameter_group_name in ("Make", "Steal", "List", "Remove"):
            self.add_arg("action", self.parameter_group_name.lower())
        else:
            self.parameter_group_name = "List"

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if raw.startswith("{"):
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError as exc:
                raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc
            if not isinstance(parsed, dict):
                raise ValueError("JSON arguments must be a JSON object.")
            self.load_args_from_dictionary(_normalize_token_args(parsed))
        else:
            load_json_arguments(self)
        self._set_parameter_group()

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(_normalize_token_args(dictionary_arguments))
        self._set_parameter_group()


class TokenCommand(CommandBase):
    cmd = "token"
    needs_admin = False
    help_cmd = """
    Prefer the dedicated commands: token-make, token-steal, token-list, token-remove

    token make -username <user> -password <password> -domain <domain> [-netonly true|false] [-name <label>]
    token steal -pid <pid>
    token list
    token remove -token_id <token_id>
    """
    description = "Change impersonation context for current user"
    version = 1
    supported_ui_features = []
    author = "@checkymander"
    argument_class = TokenArguments
    browser_script = BrowserScript(script_name="token", author="@checkymander")
    attackmapping = ["T1134.001", "T1134.003"]
    attributes = CommandAttributes(
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        action = (taskData.args.get_arg("action") or "").strip().lower()
        if action not in {"make", "steal", "list", "remove"}:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=f"Unknown action '{action}'. Expected make, steal, list, or remove.",
            )

        if action == "make":
            domain = (taskData.args.get_arg("domain") or ".").strip()
            username = (taskData.args.get_arg("username") or "").strip()
            if not username:
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error="A non-empty username is required for 'make'.",
                )
            net_only = bool(taskData.args.get_arg("netOnly"))
            display = f"make {domain}\\{username} (netOnly={net_only})"
        elif action == "steal":
            pid = taskData.args.get_arg("pid")
            if pid is None or isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error="A positive integer process ID (pid) is required for 'steal'.",
                )
            display = f"steal PID {pid}"
        elif action == "remove":
            token_id = taskData.args.get_arg("token_id")
            if token_id is None or isinstance(token_id, bool) or not isinstance(token_id, int) or token_id <= 0:
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error="A positive integer token ID (token_id) is required for 'remove'.",
                )
            display = f"remove token {token_id}"
        else:
            display = "list"

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
