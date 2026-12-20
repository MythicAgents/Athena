from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

class SchTasksStopArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="taskname",
                type=ParameterType.String,
                description="The task name to stop.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                description="Optional. The target system (local system if not specified)",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        )
                    ],
            )
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("taskname", "hostname"),
            require_args=True,
            usage="schtasks-stop -taskname <taskname> [-hostname <host>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class SchTasksStopCommand(CoffCommandBase):
    cmd = "schtasks-stop"
    needs_admin = False
    help_cmd = """
Summary: This command stops a scheduled task.
Usage:   schtasks-stop -hostname GAIA-DC -taskname \\Microsoft\\Windows\\MUI\\LpRemove
        hostname  Optional. The target system (local system if not specified)
        taskname  Required. The scheduled task name.
Note:    The full path including the task name must be given, e.g.:
            schtasks-stop \\Microsoft\\Windows\\MUI\\LpRemove
            schtasks-stop \\Microsoft\\windows\\MUI\\totallyreal

Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF
    """
    description = "This command stops a scheduled task"
    version = 1
    script_only = True
    supported_ui_features = ["T1053.005"]
    author = "@TrustedSec"
    argument_class = SchTasksStopArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/schtasksstop",
            "schtasksstop.{arch}.o",
            encoded_args=[
                generateWString(taskData.args.get_arg("hostname") or ""),
                generateWString(taskData.args.get_arg("taskname")),
            ],
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
