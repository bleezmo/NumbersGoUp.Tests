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
        [InlineData("RUN_TYPE=minutebars")]
        [InlineData("RUN_TYPE=checkprices")]
        [InlineData("RUN_TYPE=importpicks", "IMPORT_FILE=C:\\SimPicks.csv")]
        [InlineData("LocalRunner:EnableTrading=false")]
        public void LiveSettings_AreAllowed(params string[] args) => Assert.Null(Program.SimulatorArgument(args));

        [Fact]
        public void NoArguments_AreAllowed() => Assert.Null(Program.SimulatorArgument([]));

        /// <summary>These would be ignored or unknown, and end up as the full run, which trades.</summary>
        [Theory]
        [InlineData("RUN_TYPE=colect")]
        [InlineData("RUN_TYPE=Collect")]
        [InlineData("RUN_TYPE=")]
        [InlineData("RUN_TYPE")]
        [InlineData("RUN_TYPE=a=b")]
        [InlineData("run_type=collect")]
        [InlineData("--RUN_TYPE=collect")]
        [InlineData("/RUN_TYPE=collect")]
        public void MistypedRunTypes_AreFound(string argument) => Assert.Equal(argument, Program.InvalidRunType(["RUN_ONCE=true", argument]));

        [Theory]
        [InlineData("RUN_ONCE=true")]               // the scheduled task: a full run
        [InlineData("RUN_TYPE=both", "RUN_ONCE=true")]
        [InlineData("RUN_TYPE=trade")]
        [InlineData("RUN_TYPE=collect")]
        [InlineData("RUN_TYPE=bootstrap")]
        [InlineData("RUN_TYPE=migrate")]
        [InlineData("RUN_TYPE=auth")]
        [InlineData("RUN_TYPE=checkauth")]
        [InlineData("RUN_TYPE=picks")]
        [InlineData("RUN_TYPE=importpicks")]
        [InlineData("RUN_TYPE=minutebars")]
        [InlineData("RUN_TYPE=checkprices")]
        public void KnownRunTypes_AreAllowed(params string[] args) => Assert.Null(Program.InvalidRunType(args));

        [Fact]
        public void AMistypedRunType_DoesNotStart()
        {
            var (exitCode, runType) = (Environment.ExitCode, Program.RunType);
            try
            {
                // Returns before a host exists; a host would start a run.
                Program.Main(["RUN_TYPE=colect", "RUN_ONCE=true"]);

                Assert.Equal(1, Environment.ExitCode);
                Assert.Equal(runType, Program.RunType);
            }
            finally { Environment.ExitCode = exitCode; }
        }
    }
}
