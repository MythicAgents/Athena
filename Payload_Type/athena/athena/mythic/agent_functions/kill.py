from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *
from .athena_utils.cli_parser import parse_cli_arguments

class KillArguments(TaskArguments):

    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="id",
                cli_name="id",
                display_name="id",
                type=ParameterType.Number,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="ID",
                        ui_position=0,
                    ),
                ]
            ),
            CommandParameter(
                name="name",
                cli_name="name",
                display_name="name",
                type=ParameterType.String,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Name",
                        ui_position=0,
                    ),
                ]
            ),
            CommandParameter(
                name="tree",
                cli_name="tree",
                display_name="Tree",
                type=ParameterType.Boolean,
                description="Include child processes in the kill",
                default_value=False,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="ID",
                        ui_position=1,
                    ),                    
                    ParameterGroupInfo(
                        required=False,
                        group_name="Name",
                        ui_position=1,
                    )
                ],
            ),
        ]

    def _set_parameter_group(self):
        has_id = self.get_arg("id") is not None
        has_name = self.get_arg("name") is not None
        if has_id and has_name:
            raise ValueError("Specify either 'id' or 'name', not both.")
        if has_id:
            self.parameter_group_name = "ID"
        elif has_name:
            self.parameter_group_name = "Name"

    async def parse_arguments(self):
        parse_cli_arguments(self, ("_target",), require_args=True, usage=killCommand.help_cmd)
        target = self.get_arg("_target")
        if target is not None:
            self.remove_arg("_target")
            if self.get_arg("id") is not None or self.get_arg("name") is not None:
                raise ValueError(f"Unexpected positional argument(s): '{target}'.")
            cleaned = str(target).strip()
            if not cleaned:
                raise ValueError(f"Missing target PID or process name.\nUsage: {killCommand.help_cmd}")
            try:
                pid = int(cleaned)
            except ValueError:
                self.add_arg("name", cleaned)
            else:
                self.add_arg("id", pid)

        self._set_parameter_group()
        if self.get_arg("id") is None and self.get_arg("name") is None:
            raise ValueError(f"Missing required target (id or name).\nUsage: {killCommand.help_cmd}")

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        self._set_parameter_group()
        

class killCommand(CommandBase):
    cmd = "kill"
    needs_admin = False
    help_cmd = "kill [id] [-tree True/False]"
    description = "Kill a process specified by an ID"
    version = 1
    author = "@checkymander"
    argument_class = KillArguments
    attackmapping = ["T1106"]
    supported_ui_features = ["kill"]
    browser_script = BrowserScript(script_name="kill", author="@checkymander")
    attributes = CommandAttributes(
    )


    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass