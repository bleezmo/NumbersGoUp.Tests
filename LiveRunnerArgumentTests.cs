namespace NumbersGoUp.Tests
{
    /// <summary>The live runner must refuse simulator settings: it would ignore them and trade for real.</summary>
    public class LiveRunnerArgumentTests
    {
        [Theory]
        [InlineData("RUN_MODE=test")]
        [InlineData("run_mode=TEST")]
        [InlineData("--RUN_MODE=test")]
        [InlineData("RUN_MODE=tset")]
        [InlineData("RUN_MODE")]
        [InlineData("SimJitter=0.05")]
        [InlineData("--SimPitRanks=C:\\a=b.csv")]
        public void SimulatorSettings_AreFound(string argument) =>
            Assert.Equal(argument, Program.SimulatorArgument(["RUN_ONCE=true", argument]));

        [Theory]
        [InlineData("RUN_ONCE=true")]               // the scheduled task
        [InlineData("RUN_MODE=local", "RUN_ONCE=true")]
        [InlineData("RUN_TYPE=picks")]
        [InlineData("RUN_TYPE=importpicks", "IMPORT_FILE=C:\\SimPicks.csv")]
        [InlineData("LocalRunner:EnableTrading=false")]
        public void LiveSettings_AreAllowed(params string[] args) => Assert.Null(Program.SimulatorArgument(args));

        [Fact]
        public void NoArguments_AreAllowed() => Assert.Null(Program.SimulatorArgument([]));
    }
}
