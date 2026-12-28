from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.plugin_utilities import DirectSubcommandBase


class RegDeleteArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="keyPath",
                cli_name="keypath",
                display_name="Key Path",
                description="Registry key path containing the value to delete",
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
                description="Name of the registry value to delete",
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
                name="hostName",
                cli_name="hostname",
                display_name="Host Name",
                description="(Optional) Remote IP or hostname (only HKLM and HKU are remotely accessible)",
                type=ParameterType.String,
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        ui_position=2,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=RegDeleteCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class RegDeleteCommand(DirectSubcommandBase):
    cmd = "reg-delete"
    parent_command = "reg"
    needs_admin = False
    script_only = False
    help_cmd = "reg-delete <keyPath> <keyName> [-hostname <host>]"
    description = "Delete a value from a local or remote Windows registry key"
    version = 1
    author = "@checkymander"
    argument_class = RegDeleteArguments
    browser_script = BrowserScript(script_name="reg", author="@checkymander")
    attackmapping = ["T1112"]
    attributes = CommandAttributes(
        load_only=True,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        key_path = (taskData.args.get_arg("keyPath") or "").strip()
        key_name = (taskData.args.get_arg("keyName") or "").strip()
        host_name = (taskData.args.get_arg("hostName") or "").strip()

        if not key_name:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="keyName is required to delete a registry value.",
            )

        display = f"{key_path}\\{key_name}" + (f" on {host_name}" if host_name else "")

        return self.dispatch_to_parent(
            taskData,
            "delete",
            display_params=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
