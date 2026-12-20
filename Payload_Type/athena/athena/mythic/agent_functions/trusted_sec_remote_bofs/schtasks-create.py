from mythic_container.MythicCommandBase import *
from ..athena_utils.mythicrpc_utilities import get_mythic_file_bytes
from ..athena_utils.bof_utilities import CoffCommandBase, generate32bitInt, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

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
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="usermode",
                type=ParameterType.ChooseOne,
                choices=["user", "system", "xml"],
                default_value="user",
                description="Required. The username to associate with the task. (user, system, xml)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="forcemode",
                type=ParameterType.ChooseOne,
                choices=["create", "update"],
                default_value="create",
                description="Required. Creation disposition. (create, update)",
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
        parse_cli_arguments(
            self,
            ("taskfile", "taskpath", "usermode", "forcemode", "hostname"),
            require_args=True,
            usage="schtasks-create -taskfile <file> -taskpath <path> -usermode <user|system|xml> -forcemode <create|update> [-hostname <host>]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)

class SchTasksCreateCommand(CoffCommandBase):
    cmd = "schtasks-create"
    needs_admin = False
    help_cmd = "schtasks-create"
    description = "Create a scheduled task on a local or remote system (Created by TrustedSec)"
    version = 1
    script_only = True
    supported_ui_features = ["T1053.005"]
    author = "@TrustedSec"
    argument_class = SchTasksCreateArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        usermode = {"user": 0, "system": 1, "xml": 2}
        forcemode = {"create": 0, "update": 1}

        str_mode = (taskData.args.get_arg("usermode") or "").strip().lower()
        force_mode = (taskData.args.get_arg("forcemode") or "").strip().lower()

        if str_mode not in usermode:
            raise ValueError("Invalid usermode. Must be 'user', 'system', or 'xml'.")
        if force_mode not in forcemode:
            raise ValueError("Invalid forcemode. Must be 'create' or 'update'.")

        raw = await get_mythic_file_bytes(taskData.args.get_arg("taskfile"))
        if raw.startswith((b"\xff\xfe", b"\xfe\xff")):
            file_contents = raw.decode("utf-16")
        else:
            file_contents = raw.decode("utf-8-sig")

        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/schtaskscreate",
            "schtaskscreate.{arch}.o",
            encoded_args=[
                generateWString(taskData.args.get_arg("hostname") or ""),
                generateWString(taskData.args.get_arg("taskpath")),
                generateWString(file_contents),
                generate32bitInt(usermode[str_mode]),
                generate32bitInt(forcemode[force_mode]),
            ],
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
