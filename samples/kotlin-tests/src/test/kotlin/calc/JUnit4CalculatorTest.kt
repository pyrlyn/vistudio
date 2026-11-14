package calc

import org.junit.Assert.assertEquals
import org.junit.Ignore
import org.junit.Test

class JUnit4CalculatorTest {
    @Test
    fun addsNegativeNumbers() {
        assertEquals(-5, Calculator().add(-2, -3))
    }

    @Ignore("Skipped on purpose")
    @Test
    fun ignoredOnPurpose() {
        error("never runs")
    }
}