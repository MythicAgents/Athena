from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generate32bitInt, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments


class SchTasksDeleteArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="taskname",
                type=ParameterType.String,
                description="Required. The task or folder name.",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="tasktype",
                type=ParameterType.ChooseOne,
                choices=["task", "folder"],
                default_value="task",
                description="Optional. The type of target to delete (task or folder). Default: task",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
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
                        ui_position=2,
                        required=False,
                        )
                    ],
            )
        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("taskname", "tasktype", "hostname"),
            require_args=True,
            usage="schtasks-delete -taskname <taskname> [-tasktype <task|folder>] [-hostname <host>]",
        )

    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)


class SchTasksDeleteCommand(CoffCommandBase):
    cmd = "schtasks-delete"
    needs_admin = False
    help_cmd = "schtasks-delete"
    description = "Delete a scheduled task or task folder on a local or remote system (Created by TrustedSec)"
    version = 1
    script_only = True
    supported_ui_features = ["T1053.005"]
    author = "@TrustedSec"
    argument_class = SchTasksDeleteArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        tasktype = (taskData.args.get_arg("tasktype") or "").strip().lower() or "task"
        if tasktype not in {"task", "folder"}:
            raise ValueError("Invalid tasktype. Must be 'task' or 'folder'.")

        return await self.dispatch_bof(
            taskData,
            "trusted_sec_remote_bofs/schtasksdelete",
            "schtasksdelete.{arch}.o",
            encoded_args=[
                generateWString(taskData.args.get_arg("hostname") or ""),
                generateWString(taskData.args.get_arg("taskname")),
                generate32bitInt(1 if tasktype == "folder" else 0),
            ],
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
