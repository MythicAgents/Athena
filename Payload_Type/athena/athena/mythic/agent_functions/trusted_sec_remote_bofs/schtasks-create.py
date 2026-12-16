from mythic_container.MythicCommandBase import *
from ..athena_utils.mythicrpc_utilities import get_mythic_file
from ..athena_utils.bof_utilities import CoffCommandBase, generate32bitInt, generateWString

class SchTasksCreateArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="taskfile",
                type=ParameterType.File,
                description="Required. The file for the created task.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="taskpath",
                type=ParameterType.String,
                description="Required. The path for the created task.",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="usermode",
                type=ParameterType.String,
                description="Required. The username to associate with the task. (user, xml, system)",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="forcemode",
                type=ParameterType.String,
                description="Required. Creation disposition. (create, update)",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=3,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                description="Optional. The system on which to create the task.",
                default_value="",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=4,
                        required=False,
                        )
                    ],
            ),

        ]

    async def parse_arguments(self):
        if len(self.command_line) > 0:
            if self.command_line[0] == "{":
                self.load_args_from_json_string(self.command_line)
        else:
            raise ValueError("Missing arguments")
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class SchTasksCreateCommand(CoffCommandBase):
    cmd = "schtasks-create"
    needs_admin = False
    help_cmd = "schtasks-create"
    description = "Enumerate CAs and templates in the AD using Win32 functions (Created by TrustedSec)"
    version = 1
    script_only = True
    supported_ui_features = ["T1053.005"]
    author = "@TrustedSec"
    argument_class = SchTasksCreateArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        usermode = {"user": 0, "system": 1, "xml": 2}
        forcemode = {"create": 0, "update": 1}

        str_mode = taskData.args.get_arg("usermode").lower()
        force_mode = taskData.args.get_arg("forcemode").lower()

        if str_mode not in usermode:
            raise Exception("Invalid usermode. Must be 'user', 'system', or 'xml'.")
        if force_mode not in forcemode:
            raise Exception("Invalid forcemode. Must be 'create' or 'update'.")

        file_contents = await get_mythic_file(taskData.args.get_arg("taskfile"))
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/schtaskscreate",
            "schtaskscreate.{arch}.o",
            encoded_args=[
                generateWString(taskData.args.get_arg("hostname")),
                generateWString(taskData.args.get_arg("taskpath")),
                generateWString(file_contents),
                generate32bitInt(usermode[str_mode]),
                generate32bitInt(forcemode[force_mode]),
            ],
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
