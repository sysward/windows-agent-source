namespace SysWard.Tests;

/// <summary>
/// Placeholder tests to verify test infrastructure works.
/// Replace with actual tests as the codebase grows.
/// </summary>
public class PlaceholderTests
{
    [Fact]
    public void TestInfrastructure_ShouldPass()
    {
        // Arrange & Act
        var result = true;

        // Assert
        Assert.True(result, "Test infrastructure is working");
    }

    [Fact]
    public void SampleMathTest_Addition_ShouldBeCorrect()
    {
        // Arrange
        int a = 2;
        int b = 3;

        // Act
        int result = a + b;

        // Assert
        Assert.Equal(5, result);
    }

    [Theory]
    [InlineData(1, 1, 2)]
    [InlineData(2, 3, 5)]
    [InlineData(-1, 1, 0)]
    [InlineData(0, 0, 0)]
    public void SampleMathTest_Addition_WithMultipleValues(int a, int b, int expected)
    {
        // Act
        int result = a + b;

        // Assert
        Assert.Equal(expected, result);
    }
}
