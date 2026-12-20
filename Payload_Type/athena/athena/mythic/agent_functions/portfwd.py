from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

class PortfwdArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="port",
                type=ParameterType.Number,
                description="Local port to open on host where agent is running",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        name="Default",
                    ),
                ]
            ),
            CommandParameter(
                name="destination",
                type=ParameterType.String,
                description="Remote IP to connect to when a new connection comes in",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        name="Default",
                    ),
                ]
            ),
        ]

    async def parse_arguments(self):
        if(self.command_line.startswith('{')):
            self.load_args_from_json_string(self.command_line)


class PortfwdCommand(CommandBase):
    cmd = "portfwd"
    needs_admin = False
    help_cmd = "portfwd 8080 192.168.12.13:8080"
    description = "Forwards TCP connections from a local port to a remote destination"
    version = 1
    author = "@checkymander"
    argument_class = PortfwdArguments
    browser_script = BrowserScript(script_name="portfwd", author="@checkymander")
    attackmapping = ["T1090"]
    attributes = CommandAttributes(
        load_only=False,
        builtin=False
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        response.DisplayParams = "forwarding port {} to {}".format(taskData.args.get_arg("port"), taskData.args.get_arg("destination"))
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass