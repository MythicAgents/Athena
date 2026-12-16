from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString

class SchTasksRunArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="taskname",
                type=ParameterType.String,
                description="The scheduled task name to start.",
                default_value="",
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
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        )
                    ],
            )
        ]

    async def parse_arguments(self):
        if len(self.command_line) > 0:
            if self.command_line[0] == "{":
                self.load_args_from_json_string(self.command_line)
        else:
            raise ValueError("Missing arguments")
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)


class SchTasksRunCommand(CoffCommandBase):
    cmd = "schtasks-run"
    needs_admin = False
    help_cmd = """
Summary: This command runs a scheduled task.
Usage:  schtasks-run -hostname GAIA-DC -taskname \\Microsoft\\Windows\\MUI\\LpRemove
        hostname  Optional. The target system (local system if not specified)
        taskname  Required. The scheduled task name.
Note:    The full path including the task name must be given, e.g.:
            schtasks-run \\Microsoft\\Windows\\MUI\\LpRemove
            schtasks-run \\Microsoft\\windows\\MUI\\totallyreal

Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Remote-OPs-BOF
    """
    description = "This command runs a scheduled task."
    version = 1
    script_only = True
    supported_ui_features = ["T1053.005"]
    author = "@TrustedSec"
    argument_class = SchTasksRunArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/schtasksrun",
            "schtasksrun.{arch}.o",
            encoded_args=[
                generateWString(taskData.args.get_arg("hostname") or ""),
                generateWString(taskData.args.get_arg("taskname")),
            ],
        )

    async def process_response(self, response: AgentResponse):
        response.response["output"] = response.response["output"].replace("\\r\\n", "\r\n")
        pass
