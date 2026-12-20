from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import parse_cli_arguments


class TokenArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                description="Token action to perform (prefer token-make, token-steal, token-list)",
                type=ParameterType.ChooseOne,
                choices=["make", "steal", "list"],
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
            return

        if self.parameter_group_name in ("Make", "Steal", "List"):
            self.add_arg("action", self.parameter_group_name.lower())
        else:
            self.parameter_group_name = "List"

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        positional_names: tuple[str, ...] = ("action",)
        if raw and not raw.startswith("{"):
            first = raw.split(None, 1)[0].lower()
            if first == "steal":
                positional_names = ("action", "pid")
            elif first == "make":
                positional_names = ("action", "username", "password", "domain")
        parse_cli_arguments(self, positional_names)
        self._set_parameter_group()

    async def parse_dictionary(self, dictionary_arguments):
        if "netonly" in dictionary_arguments and "netOnly" not in dictionary_arguments:
            dictionary_arguments = {**dictionary_arguments, "netOnly": dictionary_arguments["netonly"]}
        self.load_args_from_dictionary(dictionary_arguments)
        self._set_parameter_group()


class TokenCommand(CommandBase):
    cmd = "token"
    needs_admin = False
    help_cmd = """
    Prefer the dedicated commands: token-make, token-steal, token-list

    token make -username <user> -password <password> -domain <domain> [-netonly true|false] [-name <label>]
    token steal -pid <pid>
    token list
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
        if action not in {"make", "steal", "list"}:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=f"Unknown action '{action}'. Expected make, steal, or list.",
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
        else:
            display = "list"

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
