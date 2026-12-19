using System.Linq;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// The exit codes are a promise between two programs that are not updated at the same moment: a launcher
    /// sitting in a player's folder is the version that folder has always had, and the updater it starts may
    /// be newer, or older, than it. Renaming these constants is fine. Changing a number is not, because an
    /// old launcher would then read "nothing to do" from a new updater that meant "it failed" - and the whole
    /// point of the handoff is that nobody is watching the code go by.
    /// </summary>
    public class UpdaterExitTests
    {
        [Theory]
        [InlineData(UpdaterExit.Ok, 0)]
        [InlineData(UpdaterExit.Failed, 1)]
        [InlineData(UpdaterExit.Usage, 2)]
        [InlineData(UpdaterExit.UpdateAvailable, 3)]
        [InlineData(UpdaterExit.NoAnswer, -1)]
        public void The_answer_codes_are_the_ones_already_in_players_hands(int constant, int written)
        {
            Assert.Equal(written, constant);
        }

        [Fact]
        public void Every_answer_means_something_different()
        {
            // Four answers the updater gives and one the launcher invents. If any two collided, one of the
            // launcher's branches would be unreachable, and the sentence it prints would belong to a
            // situation that can never be reported.
            int[] codes =
            {
                UpdaterExit.Ok, UpdaterExit.Failed, UpdaterExit.Usage,
                UpdaterExit.UpdateAvailable, UpdaterExit.NoAnswer,
            };
            Assert.Equal(codes.Length, codes.Distinct().Count());
        }
    }
}
