from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import parse_cli_arguments


class RegArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                description="Action to perform (prefer reg-query, reg-add, reg-delete)",
                type=ParameterType.ChooseOne,
                choices=["query", "add", "delete"],
                default_value="query",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default",
                    ),
                ],
            ),
            CommandParameter(
                name="keyPath",
                cli_name="keypath",
                display_name="Key Path",
                description="The path to the registry values you want to perform the action against",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=1,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="keyName",
                cli_name="keyname",
                display_name="Key Name",
                description="The name of the registry value",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    )
                ],
            ),
            CommandParameter(
                name="keyValue",
                cli_name="keyvalue",
                display_name="Key Value",
                description="The value data to set",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=3,
                    )
                ],
            ),
            CommandParameter(
                name="keyType",
                cli_name="keytype",
                display_name="Key Type",
                description="The type of registry value to set",
                type=ParameterType.ChooseOne,
                default_value="string",
                choices=[
                    "string",
                    "dword",
                    "qword",
                    "binary",
                    "multi_string",
                    "expand_string",
                ],
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=4,
                    )
                ],
            ),
            CommandParameter(
                name="hostName",
                cli_name="hostname",
                display_name="Host Name",
                description="The IP or Hostname to connect to for remote reg",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        ui_position=5,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("action", "keyPath", "keyName", "keyValue", "keyType", "hostName"),
            require_args=True,
            usage=RegCommand.help_cmd,
        )

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class RegCommand(CommandBase):
    cmd = "reg"
    needs_admin = False
    help_cmd = """
    Prefer the dedicated commands: reg-query, reg-add, reg-delete

    reg query HKLM\\Software\\Microsoft\\Windows\\CurrentVersion\\Run [-hostname <host>]
    reg add -keypath HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run -keyname MyApp -keyvalue C:\\Temp\\Athena.exe [-keytype string]
    reg delete -keypath HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run -keyname MyApp
    """
    description = "Interact with a given host using the Registry. Only HKLM and HKU can be accessed remotely."
    version = 1
    supported_ui_features = []
    author = "@checkymander"
    argument_class = RegArguments
    browser_script = BrowserScript(script_name="reg", author="@checkymander")
    attackmapping = ["T1012", "T1112"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        action = (taskData.args.get_arg("action") or "").strip().lower()
        key_path = (taskData.args.get_arg("keyPath") or "").strip()
        key_name = (taskData.args.get_arg("keyName") or "").strip()
        host_name = (taskData.args.get_arg("hostName") or "").strip()

        if action not in {"query", "add", "delete"}:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=f"Unknown action '{action}'. Expected query, add, or delete.",
            )
        if not key_path:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="keyPath is required.",
            )
        if action == "delete" and not key_name:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=f"keyName is required for '{action}'.",
            )

        target = f"{key_path}\\{key_name}" if key_name else (f"{key_path}\\(Default)" if action == "add" else key_path)
        display = f"{action} {target}" + (f" on {host_name}" if host_name else "")

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
