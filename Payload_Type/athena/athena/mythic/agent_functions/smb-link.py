from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import extract_connection_info, load_json_arguments
from .athena_utils.plugin_utilities import DirectSubcommandBase


class SmbLinkArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="hostname",
                cli_name="hostname",
                display_name="Hostname",
                type=ParameterType.String,
                description="Hostname or IP of the target SMB Athena agent",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="pipename",
                cli_name="pipename",
                display_name="Pipe Name",
                type=ParameterType.String,
                description="Named pipe the target SMB Athena agent is listening on",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="connection_info",
                cli_name="connection_info",
                display_name="Connection Info",
                type=ParameterType.ConnectionInfo,
                description="Select an existing SMB Athena payload/host from Mythic",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Mythic Link",
                        ui_position=0,
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=SmbLinkCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class SmbLinkCommand(DirectSubcommandBase):
    cmd = "smb-link"
    parent_command = "smb"
    needs_admin = False
    script_only = False
    help_cmd = "smb-link <hostname> <pipename>"
    description = "Link to a peer SMB Athena agent over a named pipe"
    version = 1
    author = "@checkymander"
    argument_class = SmbLinkArguments
    browser_script = BrowserScript(script_name="smb", author="@checkymander")
    attackmapping = ["T1572"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        group_name = taskData.args.get_parameter_group_name()
        extra_params: dict[str, object] = {}
        remove_args: tuple[str, ...] = ()

        if group_name == "Mythic Link":
            hostname, pipename = extract_connection_info(taskData.args.get_arg("connection_info"))
            extra_params = {"hostname": hostname, "pipename": pipename}
            remove_args = ("connection_info",)
        else:
            hostname = (taskData.args.get_arg("hostname") or "").strip()
            pipename = (taskData.args.get_arg("pipename") or "").strip()

        if not hostname or not pipename:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="Both hostname and pipename are required to establish an SMB link.",
            )

        return self.dispatch_to_parent(
            taskData,
            "link",
            params=extra_params,
            remove_args=remove_args,
            display_params=f"link to {hostname} with pipe {pipename}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
