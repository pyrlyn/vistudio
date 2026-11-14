package calc

import io.kotest.core.spec.style.FunSpec
import kotlin.test.assertEquals

class CalculatorSpec : FunSpec({
    val calculator = Calculator()

    test("adds in a Kotest spec") {
        assertEquals(10, calculator.add(4, 6))
    }

    test("parses in a Kotest spec") {
        assertEquals(42, calculator.parse(" 42 "))
    }
})