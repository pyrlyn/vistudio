package calc

import kotlin.test.Test
import kotlin.test.assertEquals

class KotlinTestCalculatorTest {
    @Test
    fun `adds with kotlin test`() {
        assertEquals(7, Calculator().add(3, 4))
    }
}