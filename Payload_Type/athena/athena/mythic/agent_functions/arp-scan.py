from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments

DEFAULT_TIMEOUT_SECONDS = 60


def _validate_cidr(value: str) -> None:
    if not str(value).strip():
        raise ValueError("Missing required CIDR argument.")


def _validate_timeout(value: object) -> None:
    if isinstance(value, bool) or not isinstance(value, int) or value <= 0:
        raise ValueError(f"Invalid timeout '{value}': expected a positive integer.")


class ArpScanArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="cidr",
                cli_name="cidr",
                display_name="CIDR",
                type=ParameterType.String,
                validation_func=_validate_cidr,
                description="The IPv4 CIDR (or single IPv4 address) to scan",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="timeout",
                cli_name="timeout",
                display_name="Timeout",
                type=ParameterType.Number,
                description="The timeout in seconds",
                default_value=DEFAULT_TIMEOUT_SECONDS,
                validation_func=_validate_timeout,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        ui_position=1,
                        group_name="Default",
                    ),
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=ArpScanCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class ArpScanCommand(CommandBase):
    cmd = "arp-scan"
    needs_admin = False
    help_cmd = "arp-scan <cidr> [timeout]"
    description = "Perform an ARP scan in your local network."
    version = 1
    author = "@checkymander"
    argument_class = ArpScanArguments
    browser_script = BrowserScript(script_name="arp-scan", author="@checkymander")
    attackmapping = ["T1046"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        cidr = taskData.args.get_arg("cidr")
        timeout = taskData.args.get_arg("timeout")
        display = f"{cidr} (timeout: {timeout}s)" if timeout is not None else str(cidr)
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
