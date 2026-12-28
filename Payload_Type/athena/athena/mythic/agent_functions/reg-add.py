from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments, validate_base64
from .athena_utils.plugin_utilities import DirectSubcommandBase

_REG_VALUE_TYPES = [
    "string",
    "dword",
    "qword",
    "binary",
    "multi_string",
    "expand_string",
]
_DWORD_MIN = -(2**31)
_DWORD_MAX = 2**32 - 1
_QWORD_MIN = -(2**63)
_QWORD_MAX = 2**64 - 1


class RegAddArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="keyPath",
                cli_name="keypath",
                display_name="Key Path",
                description="Registry key path (created if missing)",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="keyName",
                cli_name="keyname",
                display_name="Value Name",
                description="Name of the registry value (leave empty for Default value)",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        ui_position=1,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="keyValue",
                cli_name="keyvalue",
                display_name="Value Data",
                description="Value data to set (base64 for binary, comma-separated for multi_string)",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=2,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="keyType",
                cli_name="keytype",
                display_name="Value Type",
                description="Registry value type to set",
                type=ParameterType.ChooseOne,
                default_value="string",
                choices=_REG_VALUE_TYPES,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        ui_position=3,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="hostName",
                cli_name="hostname",
                display_name="Host Name",
                description="(Optional) Remote IP or hostname (only HKLM and HKU are remotely accessible)",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        ui_position=4,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=RegAddCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class RegAddCommand(DirectSubcommandBase):
    cmd = "reg-add"
    parent_command = "reg"
    needs_admin = False
    script_only = False
    help_cmd = "reg-add -keypath <path> -keyname <name> -keyvalue <value> [-keytype string|dword|qword|binary|multi_string|expand_string] [-hostname <host>]"
    description = "Create or update a local or remote Windows registry value"
    version = 1
    author = "@checkymander"
    argument_class = RegAddArguments
    browser_script = BrowserScript(script_name="reg", author="@checkymander")
    attackmapping = ["T1112"]
    attributes = CommandAttributes(
        load_only=True,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        key_path = (taskData.args.get_arg("keyPath") or "").strip()
        key_name = (taskData.args.get_arg("keyName") or "").strip()
        key_value = str(taskData.args.get_arg("keyValue") or "")
        key_type = (taskData.args.get_arg("keyType") or "string").strip().lower()
        host_name = (taskData.args.get_arg("hostName") or "").strip()

        if key_type not in _REG_VALUE_TYPES:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error=f"Invalid keyType '{key_type}'. Expected one of: {', '.join(_REG_VALUE_TYPES)}.",
            )

        if key_type in ("dword", "qword"):
            try:
                parsed = int(key_value, 0)
            except ValueError:
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error=f"Value '{key_value}' must be an integer for keyType '{key_type}'.",
                )
            min_val, max_val = (_DWORD_MIN, _DWORD_MAX) if key_type == "dword" else (_QWORD_MIN, _QWORD_MAX)
            if not (min_val <= parsed <= max_val):
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error=f"Value '{key_value}' is out of range for keyType '{key_type}' ({min_val} to {max_val}).",
                )
            key_value = str(parsed)
            taskData.args.add_arg("keyValue", key_value)
        elif key_type == "binary":
            try:
                validate_base64(key_value, "keyValue")
            except ValueError as exc:
                return PTTaskCreateTaskingMessageResponse(
                    TaskID=taskData.Task.ID,
                    Success=False,
                    Error=str(exc),
                )

        value_label = key_name or "(Default)"
        target = f"{key_path}\\{value_label}"
        display = f"{target} ({key_type}) = {key_value}" + (f" on {host_name}" if host_name else "")

        return self.dispatch_to_parent(
            taskData,
            "add",
            display_params=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
