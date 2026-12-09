using DotCode.Engine.Agent;

namespace DotCode.Engine.Tools.Builtin;

public static class BuiltinToolset
{
    public static List<Tool> Create(AgentRuntime runtime) =>
    [
        new AgentTool { Registry = runtime.Extensions },
        new BashTool(),
        new BashOutputTool(),
        new KillShellTool(),
        new MonitorTool(),
        new TaskOutputTool(),
        new TaskStopTool(),
        new SendMessageTool(),
        new ListAgentsTool(),
        new CronCreateTool(),
        new CronListTool(),
        new CronDeleteTool(),
        new ScheduleWakeupTool(),
        new SchedulerTool(),
        new PowerShellTool(),
        new GlobTool(),
        new GrepTool(),
        new LspTool(),
        new ReadTool(),
        new EditTool(),
        new WriteTool(),
        new NotebookEditTool(),
        new WebFetchTool(),
        new WebSearchTool(),
        new BrowserTool(),
        new ComputerTool(),
        new TodoWriteTool(),
        new ToolSearchTool(),
        new TaskCreateTool(),
        new TaskGetTool(),
        new TaskListTool(),
        new TaskUpdateTool(),
        new SkillTool { Registry = runtime.Extensions },
        new RegisterModelTool(),
        new AskUserQuestionTool(),
        new ExitPlanModeTool(),
    ];
}
