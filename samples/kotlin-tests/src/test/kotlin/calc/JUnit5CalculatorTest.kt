package calc

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Disabled
import org.junit.jupiter.api.DisplayName
import org.junit.jupiter.api.Nested
import org.junit.jupiter.api.Test
import org.junit.jupiter.params.ParameterizedTest
import org.junit.jupiter.params.provider.ValueSource

class JUnit5CalculatorTest {
    private val calculator = Calculator()

    @Test
    fun addsNumbers() {
        val sum = calculator.add(2, 3)
        println("2 + 3 = $sum")
        assertEquals(5, sum)
    }

    @Test
    @DisplayName("division by zero throws")
    fun divisionByZero() {
        assertThrows(ArithmeticException::class.java) { calculator.divide(1, 0) }
    }

    // Fails on purpose: shows the message, the stack trace with source links and the output in Test Explorer.
    @Test
    fun failsOnPurpose() {
        assertEquals(4, calculator.add(2, 3), "2 + 3 should be 4 (this test fails on purpose)")
    }

    @Disabled("Skipped on purpose")
    @Test
    fun skippedOnPurpose() {
        error("never runs")
    }

    @ParameterizedTest
    @ValueSource(strings = ["1", " 2", "3 "])
    fun parsesNumbers(text: String) {
        assertEquals(text.trim().toInt(), calculator.parse(text))
    }

    @Nested
    inner class Division {
        @Test
        fun dividesEvenly() {
            assertEquals(3, calculator.divide(9, 3))
        }
    }
}