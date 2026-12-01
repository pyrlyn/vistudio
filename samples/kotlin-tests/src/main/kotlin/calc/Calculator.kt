package calc

class Calculator {
    fun add(a: Int, b: Int): Int = a + b
    fun divide(a: Int, b: Int): Int = a / b
    fun parse(text: String): Int = text.trim().toInt()
}