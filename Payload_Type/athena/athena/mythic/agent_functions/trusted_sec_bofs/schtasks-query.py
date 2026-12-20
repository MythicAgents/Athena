from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

class SchtasksQueryArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="taskpath",
                type=ParameterType.String,
                description="The path of the scheduled task to enumerate",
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
                description="Hostname to enumerate the scheduled task of",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        )
                    ],
            ),
]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("taskpath", "hostname"),
            require_args=True,
            usage="schtasks-query -taskpath <taskpath> [-hostname <myHost>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)



    

class SchtasksQueryCommand(CoffCommandBase):
    cmd = "schtasks-query"
    needs_admin = False
    help_cmd = """
    schtasks-query -taskpath \\Microsoft\\Windows\\MUI\\LpRemove [-hostname myHost]
Note the task name must be given by full path including taskname, ex. \\Microsoft\\Windows\\MUI\\LpRemove
    
Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Situational-Awareness-BOF/ """
    description = "lists the details of the requested task"
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@TrustedSec"
    argument_class = SchtasksQueryArguments
    attackmapping = ["T1053.005"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        hostname = taskData.args.get_arg("hostname") or ""
        taskpath = taskData.args.get_arg("taskpath")

        return await self.dispatch_bof(
            taskData,
            "trusted_sec_bofs/schtasksquery",
            "schtasksquery.{arch}.o",
            encoded_args=[
                generateWString(hostname),
                generateWString(taskpath),
            ],
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
