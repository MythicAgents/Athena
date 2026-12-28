from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.plugin_utilities import DirectSubcommandBase


class RegQueryArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="keyPath",
                cli_name="keypath",
                display_name="Key Path",
                description="Registry key path to query (e.g. HKLM\\Software\\Microsoft\\Windows\\CurrentVersion\\Run)",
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
                name="hostName",
                cli_name="hostname",
                display_name="Host Name",
                description="(Optional) Remote IP or hostname (only HKLM and HKU are remotely accessible)",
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
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=RegQueryCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class RegQueryCommand(DirectSubcommandBase):
    cmd = "reg-query"
    parent_command = "reg"
    needs_admin = False
    script_only = False
    help_cmd = "reg-query <keyPath> [-hostname <host>]"
    description = "Query values under a local or remote Windows registry key"
    version = 1
    author = "@checkymander"
    argument_class = RegQueryArguments
    browser_script = BrowserScript(script_name="reg", author="@checkymander")
    attackmapping = ["T1012"]
    attributes = CommandAttributes(
        load_only=True,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        key_path = (taskData.args.get_arg("keyPath") or "").strip()
        host_name = (taskData.args.get_arg("hostName") or "").strip()
        display = f"{key_path} on {host_name}" if host_name else key_path

        return self.dispatch_to_parent(
            taskData,
            "query",
            display_params=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
