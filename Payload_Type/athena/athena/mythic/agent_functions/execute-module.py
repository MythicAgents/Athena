from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.mythicrpc_utilities import *

# create a class that extends TaskArguments class that will supply all the arguments needed for this command
class ExecuteModuleArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        # this is the part where you'd add in your additional tasking parameters
        self.args = [
            CommandParameter(
                name="file",
                type=ParameterType.File,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0
                    )            
                    ],
            ),
            CommandParameter(
                name="name",
                type=ParameterType.String,
                default_value = "",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1, 
                        required=True,
                        group_name="Default"
                    ),
                    ParameterGroupInfo(
                        required=True,
                        group_name="Existing Module",
                        ui_position=1
                    )],
            ),
            CommandParameter(
                name="entrypoint",
                type=ParameterType.String,
                default_value = "Execute",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2, 
                        required=False,
                        group_name="Default"
                    ),
                    ParameterGroupInfo(
                        required=False,
                        group_name="Existing Module",
                        ui_position=2
                    )],
            ),
            CommandParameter(
                name="arguments",
                type=ParameterType.String,
                default_value = "",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=3, 
                        required=False,
                        group_name="Default"
                    ),
                    ParameterGroupInfo(
                        required=False,
                        group_name="Existing Module",
                        ui_position=3
                    )],
            )
        ]

    # you must implement this function so that you can parse out user typed input into your paramters or load your parameters based on some JSON input
    async def parse_arguments(self):
        load_json_arguments(self)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


# this is information about the command itself
class ExecuteModuleCommand(CommandBase):
    cmd = "execute-module"
    needs_admin = False
    help_cmd = "execute-module"
    description = "Load a supported Athena module in memory and execute the function"
    version = 1
    author = ""
    argument_class = ExecuteModuleArguments
    attackmapping = ["T1620"]
    browser_script = BrowserScript(script_name="execute-module", author="@checkymander")
    attributes = CommandAttributes(
        load_only=False,
        builtin=False
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        parameter_group = taskData.args.get_parameter_group_name()
        name = taskData.args.get_arg("name")
        arguments = taskData.args.get_arg("arguments") or ""
        if parameter_group == "Existing Module":
            response.DisplayParams = "{} {}".format(name, arguments)
        else:
            original_file_name = await get_mythic_file_name(taskData.args.get_arg("file"))
            response.DisplayParams = "{}.{} {}".format(original_file_name, name, arguments)
        return response


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
