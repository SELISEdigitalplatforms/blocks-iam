using Authentication.DomainService.Services;
using FluentAssertions;

namespace XUnitTest.Auth
{
    /// <summary>SPEC36 H6/C20/C21/C23: the 5-level lock ladder and its reference table.</summary>
    public class LockoutDurationTests
    {
        public static TheoryData<int, int[]> ReferenceTable => new()
        {
            { 1, new[] { 5, 13, 35, 91, 240 } },
            { 3, new[] { 5, 13, 35, 91, 240 } },
            { 5, new[] { 5, 13, 35, 91, 240 } },
            { 10, new[] { 10, 22, 49, 108, 240 } },
            { 15, new[] { 15, 30, 60, 120, 240 } },
            { 30, new[] { 30, 50, 85, 143, 240 } },
            { 60, new[] { 60, 85, 120, 170, 240 } },
            { 120, new[] { 120, 143, 170, 202, 240 } },
            { 200, new[] { 200, 209, 219, 229, 240 } },
            { 240, new[] { 240, 240, 240, 240, 240 } },
            { 300, new[] { 300, 300, 300, 300, 300 } },
        };

        [Theory]
        [MemberData(nameof(ReferenceTable))]
        public void Ladder_MatchesTheReferenceTable_AndTheSixthLockStaysAtTheTop(int lockTime, int[] expected)
        {
            for (var level = 0; level < expected.Length; level++)
            {
                AuthenticationRepository.LockoutDurationMinutes(previousLocks: level, baseDurationMinutes: lockTime).Should().Be(expected[level], "level {0}", level);
            }

            AuthenticationRepository.LockoutDurationMinutes(previousLocks: 5, baseDurationMinutes: lockTime).Should().Be(expected[4], "a 6th lock stays at level 4");
            AuthenticationRepository.LockoutDurationMinutes(previousLocks: 40, baseDurationMinutes: lockTime).Should().Be(expected[4], "old-ladder counts cap at level 4");
        }

        [Fact]
        public void Ladder_NeverDecreases_ForAnyLockTime()
        {
            for (var x = -5; x <= 400; x++)
            {
                var previous = 0;
                for (var level = 0; level <= 6; level++)
                {
                    var minutes = AuthenticationRepository.LockoutDurationMinutes(level, x);
                    minutes.Should().BeGreaterThanOrEqualTo(previous, "x={0} level={1}", x, level);
                    minutes.Should().BeGreaterThanOrEqualTo(AuthenticationRepository.MinLockoutDurationInMinutes);
                    previous = minutes;
                }

                previous.Should().Be(Math.Max(Math.Max(x, AuthenticationRepository.MinLockoutDurationInMinutes), AuthenticationRepository.MaxLockoutDurationInMinutes));
            }
        }

        [Fact]
        public void TenantBaseLongerThanTheCap_IsNeverShortened()
        {
            AuthenticationRepository.LockoutDurationMinutes(previousLocks: 3, baseDurationMinutes: 300).Should().Be(300);
        }

        [Fact]
        public void LadderConstants_AreTheSpecValues()
        {
            AuthenticationRepository.MaxLockoutDurationInMinutes.Should().Be(240);
            AuthenticationRepository.LockoutLadderResetDays.Should().Be(7);
            AuthenticationRepository.MinLockoutDurationInMinutes.Should().Be(5);
            AuthenticationRepository.LockoutLadderLevels.Should().Be(5);
            AuthenticationRepository.FailedLoginMemory.Should().Be(TimeSpan.FromHours(24));
        }

        [Theory]
        [InlineData(4, 2, 4)]    // two days ago: the count carries
        [InlineData(4, 8, 0)]    // eight days ago: the ladder restarts
        [InlineData(9, 1, 9)]    // old-ladder counts carry too (capped by the duration, not here)
        public void PreviousLocksInLadder_RestartsAfterSevenQuietDays(int lockoutCount, int daysAgo, int expected)
        {
            var now = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
            AuthenticationRepository.PreviousLocksInLadder(lockoutCount, now.AddDays(-daysAgo), now).Should().Be(expected);
        }
    }
}
